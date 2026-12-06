using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Batch3RoutingAndRenderTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-b3-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-b3-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Batch3RoutingAndRenderTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void InstallPiperVoice(string id, string espeakLang = "ru")
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "stub");
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "{{espeakLang}}" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
    }

    private HostConfig LoadConfig(string settingsJson)
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), settingsJson);
        var cfg = new HostConfig(Data, Models);
        cfg.Reload(force: true);
        return cfg;
    }

    // --------------------------------------------------- 3A: Script Routing (#97)

    [Fact]
    public void ResolveScriptRuns_splits_English_Russian_Hebrew_to_mapped_voices_and_stays_off_when_disabled()
    {
        InstallPiperVoice("ru_RU-irina-medium", "ru");
        const string paragraph = "Hello friend! Привет друг! שלום חבר!";

        var enabledCfg = LoadConfig("""
            {
              "DefaultVoice": "M1",
              "Language": "en",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "ru": "piper:ru_RU-irina-medium",
                "he": "supertonic:F2"
              }
            }
            """);

        var runs = enabledCfg.ResolveScriptRuns(
            paragraph, explicitVoice: null, explicitLanguage: null, rateScale: 1.0, out string? fallbackNotice);
        Assert.Equal(3, runs.Count);
        Assert.Null(fallbackNotice);

        var enOpts = Assert.IsType<SupertonicOptions>(runs[0].Plan.Synthesis);
        Assert.Equal("M1", enOpts.VoiceId);
        Assert.Equal("en", runs[0].Language);

        var ruOpts = Assert.IsType<PiperOptions>(runs[1].Plan.Synthesis);
        Assert.Equal("ru_RU-irina-medium", ruOpts.VoiceId);
        Assert.Equal("ru", runs[1].Language);

        var heOpts = Assert.IsType<SupertonicOptions>(runs[2].Plan.Synthesis);
        Assert.Equal("F2", heOpts.VoiceId);
        Assert.Equal("he", runs[2].Language);

        // AutoDetectLanguage = false leaves routing untouched (single default run).
        var disabledCfg = LoadConfig("""
            {
              "DefaultVoice": "M1",
              "Language": "en",
              "AutoDetectLanguage": false,
              "LanguageVoices": {
                "ru": "piper:ru_RU-irina-medium"
              }
            }
            """);

        var unsplit = disabledCfg.ResolveScriptRuns(
            paragraph, explicitVoice: null, explicitLanguage: null, rateScale: 1.0, out string? disabledNotice);
        Assert.Null(disabledNotice);
        var only = Assert.Single(unsplit);
        Assert.Equal(0, only.Start);
        Assert.Equal(paragraph.Length, only.Length);
        Assert.Equal("M1", Assert.IsType<SupertonicOptions>(only.Plan.Synthesis).VoiceId);
    }

    [Fact]
    public void Missing_mapped_voice_falls_back_cleanly_to_default_voice_with_notice()
    {
        var cfg = LoadConfig("""
            {
              "DefaultVoice": "M1",
              "Language": "en",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "piper:he_IL-uninstalled-medium"
              }
            }
            """);

        var runs = cfg.ResolveScriptRuns(
            "Hello! שלום!", explicitVoice: null, explicitLanguage: null, rateScale: 1.0, out string? fallbackNotice);
        Assert.Equal(2, runs.Count);

        Assert.Equal("M1", Assert.IsType<SupertonicOptions>(runs[1].Plan.Synthesis).VoiceId);
        Assert.NotNull(fallbackNotice);
        Assert.Contains("not installed", fallbackNotice);
    }

    // --------------------------------------------------- 3C: Render Silence & Pitch Parity (#84)

    private sealed class PaddedToneSynth(int sampleRate = 24000, int leadZeroMs = 400, int tailZeroMs = 300) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            int lead = sampleRate * leadZeroMs / 1000;
            int body = sampleRate * 300 / 1000;
            int tail = sampleRate * tailZeroMs / 1000;
            var pcm = new short[lead + body + tail];
            for (int i = 0; i < body; i++)
            {
                double t = (double)i / sampleRate;
                pcm[lead + i] = (short)(Math.Sin(2.0 * Math.PI * 240.0 * t) * 10000);
            }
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

    private async Task<(int TotalSamples, List<RenderMark> Marks)> RunRenderAsync(
        HostConfig config,
        ISynthesizer synth,
        Request request)
    {
        string sockSubDir = Path.Combine(_socketDir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(sockSubDir);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockSubDir);

        using var engines = new EngineRoutingSynthesizer(
            synth,
            config.PiperVoices,
            _ => synth,
            () => SpeechStateProbe.Idle,
            _ => { });
        using var sink = new LazyAudioSink(synth.SampleRate, r => new NullSink(r));
        using var session = new SpeechSession(engines, sink, config.SessionOptions);
        using var server = new DaemonServer(
            new DaemonOptions(),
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

        int totalSamples = 0;
        var marks = new List<RenderMark>();

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(request));
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                Assert.NotNull(r);
                Assert.True(r!.Ok, r.Error);
                if (r.Audio is { } chunk)
                {
                    if (chunk.Marks is { } m) marks.AddRange(m);
                    if (!string.IsNullOrEmpty(chunk.Pcm))
                    {
                        byte[] pcmBytes = Convert.FromBase64String(chunk.Pcm);
                        totalSamples += pcmBytes.Length / sizeof(short);
                    }
                    if (chunk.Final) break;
                }
            }
        }

        cts.Cancel();
        try { await serveTask; } catch (OperationCanceledException) { }
        return (totalSamples, marks);
    }

    [Fact]
    public async Task Render_applies_TrimChunkEdges_Pitch_and_Speechd_default_TrimLeadingSilence()
    {
        var synth = new PaddedToneSynth(sampleRate: 24000, leadZeroMs: 450, tailZeroMs: 500);
        const string twoChunkText =
            "First sentence has more than sixty four characters so the lead chunker splits right here. "
            + "Second sentence follows right after it.";

        // 1. Untrimmed (TrimChunkEdges = false): two full chunks = 2 * (450 + 300 + 500) = 2500 ms (60,000 samples).
        var untrimmedCfg = LoadConfig("""{ "EngineSpeed": 1.0, "DspRate": 1.0, "TrimChunkEdges": false, "TrimLeadingSilence": false }""");
        var (untrimmedSamples, _) = await RunRenderAsync(untrimmedCfg, synth, new Request
        {
            Verb = RequestVerb.Render,
            Text = twoChunkText,
        });
        Assert.Equal(60000, untrimmedSamples);

        // 2. Default export (TrimChunkEdges = true, TrimLeadingSilence = false):
        //    trims chunk 0's 500 ms tail -> 250 ms SentenceKeepMs and chunk 1's 450 ms lead -> 250 ms SentenceKeepMs
        //    (saving 450 ms = 10,800 samples -> ~49,200 samples).
        var defaultCfg = LoadConfig("""{ "EngineSpeed": 1.0, "DspRate": 1.0 }""");
        var (exportSamples, _) = await RunRenderAsync(defaultCfg, synth, new Request
        {
            Verb = RequestVerb.Render,
            Text = twoChunkText,
        });
        Assert.InRange(exportSamples, 48800, 49600);

        // 3. SpeechD client (ClientKind = "speechd"): enables TrimLeadingSilence by default,
        //    trimming chunk 0's 450 ms lead down to 25 ms LeadKeepMs as well, and applies Request.Pitch
        //    while keeping SSML marks aligned.
        var (speechdSamples, marks) = await RunRenderAsync(defaultCfg, synth, new Request
        {
            Verb = RequestVerb.Render,
            ClientKind = Request.ClientKindSpeechd,
            Marks = true,
            Pitch = 50,
            Text = "<speak>Hello <mark name=\"m1\"/>world.</speak>",
        });
        var (nonSpeechdSsml, _) = await RunRenderAsync(defaultCfg, synth, new Request
        {
            Verb = RequestVerb.Render,
            Marks = true,
            Pitch = 50,
            Text = "<speak>Hello <mark name=\"m1\"/>world.</speak>",
        });
        Assert.True(speechdSamples < nonSpeechdSsml - 8000,
            $"Expected SpeechD lead trim ({speechdSamples}) to be shorter than non-SpeechD render ({nonSpeechdSsml}).");
        var mark = Assert.Single(marks);
        Assert.Equal("m1", mark.Name);
        Assert.InRange(mark.Sample, 1, speechdSamples - 1);
    }
}
