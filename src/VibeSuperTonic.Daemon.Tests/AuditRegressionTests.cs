using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon.Interop;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AuditRegressionTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-aud-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-aud-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public AuditRegressionTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Models);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void PortalBackground_BuildExecCommand_uses_AppImage_daemon_subcommand_and_escapes_specials()
    {
        string cmd = PortalBackground.BuildExecCommand(
            "/opt/My \"App\" $100%.AppImage",
            "/opt/vst");

        Assert.EndsWith(" daemon --preload", cmd);
        Assert.DoesNotContain("--daemon", cmd);
        Assert.Contains("%%", cmd);
        Assert.Contains(@"\\$", cmd);
        Assert.Contains(@"\\""", cmd);
    }

    [Fact]
    public void PortalBackground_persists_portal_autostart_flag_in_dataDir()
    {
        var snap = new LinuxDataPaths.SandboxPick(
            LinuxDataPaths.SandboxKind.Snap, "vibesupertonic", Data, "snap", "/snap/vibesupertonic/current", _root);

        var bg1 = new PortalBackground(_ => { }, sandbox: () => snap, dataDir: Data);
        Assert.False(bg1.IsEnabled());

        File.WriteAllText(Path.Combine(Data, "autostart.portal"), "enabled\n");
        var bg2 = new PortalBackground(_ => { }, sandbox: () => snap, dataDir: Data);
        Assert.True(bg2.IsEnabled());
    }

    [Fact]
    public void PiperVoiceStore_Invalidate_clears_cached_config()
    {
        string voiceId = "en_US-inv-medium";
        WritePiperVoice(voiceId, sampleRate: 22050);

        var store = new PiperVoiceStore(Models);
        Assert.Equal(22050, store.Config(voiceId)?.SampleRate);

        // Overwrite the voice config with a different sample rate and invalidate.
        WritePiperVoice(voiceId, sampleRate: 16000);
        store.Invalidate();

        Assert.Equal(16000, store.Config(voiceId)?.SampleRate);
    }

    [Fact]
    public void EngineRoutingSynthesizer_refuses_explicit_missing_piper_voice()
    {
        var supertonic = new CountingSynth(44100);
        var store = new PiperVoiceStore(Models);
        using var engines = new EngineRoutingSynthesizer(
            supertonic,
            store,
            _ => new CountingSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { });

        var ex = Assert.Throws<InvalidOperationException>(() =>
            engines.Synthesize("hello", new PiperOptions("en_US-missing-medium")));
        Assert.Contains("not installed", ex.Message);
        Assert.Equal(0, supertonic.Calls);
    }

    [Fact]
    public async Task DaemonServer_CheckModelsReady_allows_Piper_only_install_without_Supertonic_onnx()
    {
        // Note: Models/onnx intentionally does NOT exist.
        string voiceId = "en_US-onlypiper-medium";
        WritePiperVoice(voiceId, sampleRate: 22050);
        File.WriteAllText(Path.Combine(Data, "settings.json"),
            $$"""{"VoiceId":"piper:{{voiceId}}"}""");

        var supertonic = new CountingSynth(44100);
        var piper = new CountingSynth(22050);
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var engines = new EngineRoutingSynthesizer(
            supertonic,
            config.PiperVoices,
            _ => piper,
            () => SpeechStateProbe.Idle,
            _ => { });
        using var sink = new LazyAudioSink(44100, r => new NullSink(r));
        using var session = new SpeechSession(engines, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(), config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)),
            sink, engines: engines);

        var resp = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Hello Piper only." });
        Assert.True(resp.Ok, resp.Error);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(piper.Calls > 0);
        Assert.Equal(0, supertonic.Calls);
    }

    [Fact]
    public async Task DaemonServer_RenderAsync_emits_silence_and_marks_without_calling_synthesizer()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));

        var supertonic = new ThrowingSynth(44100);
        var config = new HostConfig(Data, Models);
        using var engines = new EngineRoutingSynthesizer(
            supertonic,
            config.PiperVoices,
            _ => new ThrowingSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { });
        using var sink = new LazyAudioSink(44100, r => new NullSink(r));
        using var session = new SpeechSession(engines, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(), config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)),
            sink, engines: engines);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serveTask = server.RunAsync(cts.Token);

        // Wait briefly for the Unix socket to bind.
        string sockPath = Protocol.SocketPath();
        for (int i = 0; i < 50 && !File.Exists(sockPath); i++)
            await Task.Delay(20, cts.Token);

        var replies = new List<Response>();
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(Protocol.EndPoint(sockPath), cts.Token);
            using var stream = new NetworkStream(client, ownsSocket: false);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                Text = "<speak><mark name=\"m1\"/><break time=\"100ms\"/><mark name=\"m2\"/></speak>",
                Marks = true,
            }));

            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                if (r is not null)
                {
                    replies.Add(r);
                    if (r.Audio?.Final == true || !r.Ok) break;
                }
            }
        }

        cts.Cancel();
        try { await serveTask; } catch (OperationCanceledException) { }

        Assert.Contains(replies, r => r.Audio is { SampleRate: > 0, Pcm: null, Final: false });
        Assert.Contains(replies, r => r.Audio is { Pcm.Length: > 0 });
        Assert.Contains(replies, r => r.Audio?.Marks?.Any(m => m.Name == "m1") == true);
        Assert.Contains(replies, r => r.Audio?.Marks?.Any(m => m.Name == "m2") == true);
        Assert.True(replies[^1].Ok);
        Assert.True(replies[^1].Audio?.Final == true);
    }

    private void WritePiperVoice(string voiceId, int sampleRate)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, voiceId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, $"{voiceId}.onnx"), [0x01, 0x02]);
        File.WriteAllText(Path.Combine(dir, $"{voiceId}.onnx.json"), $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2], "a": [3] },
              "num_speakers": 1
            }
            """);
    }

    private sealed class CountingSynth(int sampleRate) : ISynthesizer
    {
        public int Calls { get; private set; }
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            Calls++;
            return new short[SampleRate / 20];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class ThrowingSynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            throw new InvalidOperationException("Synthesize should not have been called for silence-only SSML.");
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NullSink(int sampleRate) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _written, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }
}
