using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class SupertonicVoiceLifecycleTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-st-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-st-daemon-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public SupertonicVoiceLifecycleTests()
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

    private sealed class NullSink(int rate = 44100) : IAudioSink
    {
        public int SampleRate { get; } = rate;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class TrackedSynth(int rate = 44100) : ISynthesizer
    {
        public int SampleRate => rate;
        public bool Disposed { get; private set; }
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[SampleRate / 10];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static (Manifest Manifest, Dictionary<string, byte[]> Routes) MakeSupertonicManifest(int port, params string[] styles)
    {
        var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = new List<ManifestEntry>();

        foreach (string name in SupertonicVoiceInstaller.RequiredOnnxFiles)
        {
            byte[] data = Encoding.UTF8.GetBytes($"onnx-{name}");
            string route = $"/onnx/{name}";
            routes[route] = data;
            files.Add(new ManifestEntry
            {
                Path = $"models/onnx/{name}",
                Url = $"http://127.0.0.1:{port}{route}",
                Sha256 = Sha256Hex(data),
                Bytes = data.Length,
            });
        }

        foreach (string style in styles)
        {
            byte[] data = Encoding.UTF8.GetBytes($"{{\"style\":\"{style}\"}}");
            string route = $"/voice_styles/{style}.json";
            routes[route] = data;
            files.Add(new ManifestEntry
            {
                Path = $"models/voice_styles/{style}.json",
                Url = $"http://127.0.0.1:{port}{route}",
                Sha256 = Sha256Hex(data),
                Bytes = data.Length,
            });
        }

        return (new Manifest { Version = "1", Files = files }, routes);
    }

    [Fact]
    public async Task Supertonic_voices_can_be_installed_listed_removed_unloaded_and_optcache_purged()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        // Install a Piper voice and set it as default so Supertonic voices can be removed cleanly without --force,
        // and later switch default to supertonic:F2 to verify the default-voice removal guard.
        string piperDir = Path.Combine(Models, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(piperDir);
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx"), "fake-piper");
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{ "VoiceId": "piper:en_US-lessac-medium" }""");

        var (_, dummyRoutes) = MakeSupertonicManifest(1, "F2", "M1");
        using var http = new TcpListener(IPAddress.Loopback, 0);
        http.Start();
        int port = ((IPEndPoint)http.LocalEndpoint).Port;
        using var httpCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var (manifest, routes) = MakeSupertonicManifest(port, "F2", "M1");
        _ = dummyRoutes;
        var httpTask = Task.Run(async () =>
        {
            while (!httpCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await http.AcceptTcpClientAsync(httpCts.Token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(httpCts.Token);
                    while (await reader.ReadLineAsync(httpCts.Token) is { Length: > 0 }) { }

                    string route = requestLine?.Split(' ') is { Length: >= 2 } parts ? parts[1] : "";
                    byte[] body = routes[route];
                    byte[] hdr = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(hdr, httpCts.Token);
                    await stream.WriteAsync(body, httpCts.Token);
                    await stream.FlushAsync(httpCts.Token);
                }, httpCts.Token);
            }
        });

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var builtSynths = new List<TrackedSynth>();
        var initialDecision = new ExecutionDecision(2, ExecutionProviders.Cpu, "test", FromProfile: false);
        var initialSt = new TrackedSynth(44100);
        builtSynths.Add(initialSt);
        int builtSupertonicSessions = 1;
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            initialDecision,
            interOpThreads: 1,
            (_, _, _) =>
            {
                builtSupertonicSessions++;
                var s = new TrackedSynth(44100);
                builtSynths.Add(s);
                return s;
            },
            cpuFallbackDecision: () => initialDecision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: initialSt);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(() => switcher, modelsRoot: Models),
                new PiperEngineProvider(config.PiperVoices, _ => new TrackedSynth(22050)),
            ]);
        using var session = new SpeechSession(registry, new NullSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);
        server.SetCatalogForTest(new PiperCatalog());
        server.SetKokoroCatalogForTest(new KokoroCatalog());
        server.SetPhononCatalogForTest(new PhononCatalog());
        server.SetBlueTtsCatalogForTest(new BlueTtsCatalog());
        server.SetSupertonicManifestForTest(manifest);

        server.Bind();
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serving = server.RunAsync(serverCts.Token);

        try
        {
            // 1. Before install: F2 and M1 are in Available, none in Installed.
            var before = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(before.Ok);
            Assert.DoesNotContain(before.Voices!.Installed, v => v.Engine == "supertonic");
            var availF2 = Assert.Single(before.Voices.Available, v => v.Id == "supertonic:F2");
            Assert.Equal("OpenRAIL-M", availF2.Licence);
            Assert.Equal(SupertonicVoiceInstaller.LicenceUrl, availF2.LicenceUrl);
            Assert.True(availF2.Bytes > 0);
            Assert.Single(before.Voices.Available, v => v.Id == "supertonic:M1");

            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(sock, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            async Task<Response> SendStreamAndReadFinalAsync(Request req)
            {
                await writer.WriteLineAsync(Protocol.Encode(req));
                while (true)
                {
                    string? line = await reader.ReadLineAsync(serverCts.Token);
                    Assert.NotNull(line);
                    var r = Protocol.TryDecode<Response>(line!);
                    Assert.NotNull(r);
                    if (r!.VoiceProgress is null)
                        return r;
                }
            }

            // 2. Licence refusal when AcceptLicence is missing.
            var refused = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceInstall,
                Voice = "supertonic:F2",
            });
            Assert.False(refused.Ok);
            Assert.Contains("acceptLicence", refused.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. Install supertonic:F2 and supertonic:M1 with AcceptLicence = true.
            var instF2 = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceInstall,
                Voice = "supertonic:F2",
                AcceptLicence = true,
            });
            Assert.True(instF2.Ok, instF2.Error);
            Assert.True(config.IsVoiceInstalled("supertonic:F2"));

            var instM1 = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceInstall,
                Voice = "supertonic:M1",
                AcceptLicence = true,
            });
            Assert.True(instM1.Ok, instM1.Error);
            Assert.True(config.IsVoiceInstalled("supertonic:M1"));

            // 4. Voices now lists supertonic:F2 and supertonic:M1 individually in Installed, and VoicePicker still expands them.
            var afterInstall = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(afterInstall.Ok);
            Assert.Single(afterInstall.Voices!.Installed, v => v.Id == "supertonic:F2");
            Assert.Single(afterInstall.Voices.Installed, v => v.Id == "supertonic:M1");
            Assert.DoesNotContain(afterInstall.Voices.Available, v => v.Engine == "supertonic");
            Assert.Equal(
                ["supertonic:F2", "supertonic:M1"],
                VoicePicker.Voices(afterInstall.Voices.Installed, "supertonic", "").Select(r => r.Value).ToArray());

            // Warm Supertonic session via registry so slot and ResilientSynthesizer are active before removal.
            Assert.Null(registry.Select("supertonic:F2").Error);
            registry.Synthesize("hello", new SupertonicOptions("F2", "en", 8, 1.0f, 0f));
            Assert.True(switcher.IsSessionLoaded);
            Assert.Contains("supertonic", registry.LoadedEnginesSnapshot);

            // Plant .optcache entries for supertonic and piper, PLUS a legacy
            // models/onnx-optimized/ keyed file, to verify complete purge on last voice removal.
            string optCache = OptCacheManager.CacheDirectoryFor(Models);
            Directory.CreateDirectory(optCache);
            string stCache = Path.Combine(optCache, "supertonic__vocoder.optimized-x64-0123456789abcdef.onnx");
            string piperCache = Path.Combine(optCache, "piper-en_US-lessac-medium__model.optimized-x64-0123456789abcdef.onnx");
            File.WriteAllText(stCache, "st-opt");
            File.WriteAllText(piperCache, "piper-opt");

            string legacyOpt = Path.Combine(Models, "onnx-optimized");
            Directory.CreateDirectory(legacyOpt);
            string legacyKeyed = Path.Combine(legacyOpt, "vocoder.optimized-x64-ee176a6ad0a9c7f2.onnx");
            File.WriteAllText(legacyKeyed, "legacy-st-opt");

            // 5. Removing non-last Supertonic voice keeps shared onnx/, warm session, and optcache!
            var rmM1 = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "supertonic:M1" });
            Assert.True(rmM1.Ok, rmM1.Error);
            Assert.False(config.IsVoiceInstalled("supertonic:M1"));
            Assert.True(config.IsVoiceInstalled("supertonic:F2"));
            Assert.True(Directory.Exists(Path.Combine(Models, "onnx")));
            Assert.True(switcher.IsSessionLoaded, "Removing non-last Supertonic style should keep shared session warm.");
            Assert.True(File.Exists(stCache));

            // 6. When supertonic:F2 is the configured default, VoiceRemove refuses without Force.
            File.WriteAllText(Path.Combine(Data, "settings.json"), """{ "VoiceId": "supertonic:F2", "DefaultVoice": "F2" }""");
            config.Reload(force: true);
            var rmDefaultRefused = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "supertonic:F2" });
            Assert.False(rmDefaultRefused.Ok);
            Assert.Contains("default voice", rmDefaultRefused.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(config.IsVoiceInstalled("supertonic:F2"));

            // 7. Switch default back to Piper and remove last Supertonic voice -> unloads session, deletes onnx/, purges supertonic optcache only!
            File.WriteAllText(Path.Combine(Data, "settings.json"), """{ "VoiceId": "piper:en_US-lessac-medium" }""");
            config.Reload(force: true);
            var rmLast = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "supertonic:F2" });
            Assert.True(rmLast.Ok, rmLast.Error);
            Assert.False(config.IsVoiceInstalled("supertonic:F2"));
            Assert.False(Directory.Exists(Path.Combine(Models, "onnx")), "Removing last Supertonic style must reclaim models/onnx/.");
            Assert.DoesNotContain("supertonic", registry.LoadedEnginesSnapshot);
            Assert.False(switcher.IsSessionLoaded, "Removing last Supertonic style must unload resident Supertonic session.");
            Assert.Null(registry.ActiveEngine);
            Assert.True(SpinWait.SpinUntil(() => initialSt.Disposed, TimeSpan.FromSeconds(5)));
            Assert.False(File.Exists(stCache), "Supertonic optcache must be purged when last style is removed.");
            Assert.False(File.Exists(legacyKeyed), "Legacy models/onnx-optimized/ keyed graphs must be purged when last style is removed.");
            Assert.False(Directory.Exists(legacyOpt), "Empty models/onnx-optimized/ directory must be removed.");
            Assert.True(File.Exists(piperCache), "Other engines' optcache must stay intact.");

            // 8. Voices now shows both F2 and M1 back under Available!
            var afterRemoveAll = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(afterRemoveAll.Ok);
            Assert.DoesNotContain(afterRemoveAll.Voices!.Installed, v => v.Engine == "supertonic");
            Assert.Single(afterRemoveAll.Voices.Available, v => v.Id == "supertonic:F2");
            Assert.Single(afterRemoveAll.Voices.Available, v => v.Id == "supertonic:M1");
        }
        finally
        {
            serverCts.Cancel();
            httpCts.Cancel();
            http.Stop();
            try { await serving; } catch (OperationCanceledException) { }
            try { await httpTask; } catch { }
        }
    }
}
