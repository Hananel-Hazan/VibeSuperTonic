using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Models;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class SupertonicVoiceInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-st-inst-{Guid.NewGuid():N}");

    public SupertonicVoiceInstallerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static (Manifest Manifest, Dictionary<string, byte[]> Payloads) MakeManifest(
        int port,
        params string[] styles)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = new List<ManifestEntry>();

        foreach (string name in SupertonicVoiceInstaller.RequiredOnnxFiles)
        {
            byte[] data = Encoding.UTF8.GetBytes($"shared-onnx-{name}-payload");
            string route = $"/onnx/{name}";
            payloads[route] = data;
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
            payloads[route] = data;
            files.Add(new ManifestEntry
            {
                Path = $"models/voice_styles/{style}.json",
                Url = $"http://127.0.0.1:{port}{route}",
                Sha256 = Sha256Hex(data),
                Bytes = data.Length,
            });
        }

        return (new Manifest { Version = "1", Files = files }, payloads);
    }

    private static (TcpListener Listener, int Port, CancellationTokenSource Cts, Task Server) StartHttp(
        IReadOnlyDictionary<string, byte[]> routes)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(cts.Token);
                    while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }

                    string route = requestLine?.Split(' ') is { Length: >= 2 } parts ? parts[1] : "";
                    if (routes.TryGetValue(route, out byte[]? body))
                    {
                        byte[] hdr = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(hdr, cts.Token);
                        await stream.WriteAsync(body, cts.Token);
                    }
                    else
                    {
                        byte[] hdr = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(hdr, cts.Token);
                    }
                    await stream.FlushAsync(cts.Token);
                }, cts.Token);
            }
        });

        return (listener, port, cts, server);
    }

    [Fact]
    public void CatalogVoices_and_SharedOnnxEntries_reject_hostile_paths_and_non_http_urls()
    {
        var hostile = new Manifest
        {
            Files =
            [
                new ManifestEntry { Path = "models/voice_styles/../escape.json", Url = "https://example.com/a.json", Bytes = 10 },
                new ManifestEntry { Path = "/etc/passwd", Url = "https://example.com/b.json", Bytes = 10 },
                new ManifestEntry { Path = "models/voice_styles/nested/F1.json", Url = "https://example.com/c.json", Bytes = 10 },
                new ManifestEntry { Path = "models/voice_styles/F2.json", Url = "file:///etc/passwd", Bytes = 10 },
                new ManifestEntry { Path = "models/other/F3.json", Url = "https://example.com/d.json", Bytes = 10 },
                new ManifestEntry { Path = "models/onnx/../evil.onnx", Url = "https://example.com/e.onnx", Bytes = 10 },
                new ManifestEntry { Path = "models/voice_styles/F4.json", Url = "https://example.com/F4.json", Bytes = 42 },
                new ManifestEntry { Path = "models/onnx/tts.json", Url = "https://example.com/tts.json", Bytes = 99 },
            ],
        };

        var voices = SupertonicVoiceInstaller.CatalogVoices(hostile);
        var onlyVoice = Assert.Single(voices);
        Assert.Equal("F4", onlyVoice.Id);
        Assert.Equal("F4 (Female)", onlyVoice.Name);

        var shared = SupertonicVoiceInstaller.SharedOnnxEntries(hostile);
        var onlyShared = Assert.Single(shared);
        Assert.Equal("onnx/tts.json", onlyShared.Path);
    }

    [Fact]
    public async Task Install_and_Remove_manage_shared_onnx_pack_and_reclaim_on_last_voice()
    {
        var (dummyManifest, _) = MakeManifest(1, "F2", "M1");
        var installer = new SupertonicVoiceInstaller(_root);

        long expectedFirstBytes = dummyManifest.Files
            .Where(f => f.Path.StartsWith("models/onnx/", StringComparison.Ordinal) || f.Path.EndsWith("/F2.json", StringComparison.Ordinal))
            .Sum(f => f.Bytes);
        var f2Preview = SupertonicVoiceInstaller.FindVoice(dummyManifest, "F2")!;
        Assert.Equal(expectedFirstBytes, installer.EstimatedDownloadBytes(dummyManifest, f2Preview));

        var (_, routes) = MakeManifest(1, "F2", "M1");
        var (listener, port, cts, serverTask) = StartHttp(routes);
        try
        {
            var (manifest, _) = MakeManifest(port, "F2", "M1");
            var f2 = SupertonicVoiceInstaller.FindVoice(manifest, "f2")!;
            var m1 = SupertonicVoiceInstaller.FindVoice(manifest, "M1")!;

            var res1 = await installer.InstallAsync(f2, manifest);
            Assert.True(res1.Ok, res1.Message);
            Assert.True(installer.IsModelInstalled());
            Assert.True(installer.IsInstalled("F2"));
            Assert.False(installer.IsInstalled("M1"));
            Assert.Equal(["F2"], installer.Installed());

            // Once shared ONNX is installed, estimated download for a second style is ONLY that style file!
            Assert.Equal(m1.Bytes, installer.EstimatedDownloadBytes(manifest, m1));

            var res2 = await installer.InstallAsync(m1, manifest);
            Assert.True(res2.Ok, res2.Message);
            Assert.Equal(["F2", "M1"], installer.Installed());

            // Removing a non-last style deletes ONLY its style JSON and preserves onnx/ + the other style.
            var rmFirst = installer.Remove("f2");
            Assert.True(rmFirst.Ok, rmFirst.Message);
            Assert.False(installer.IsInstalled("F2"));
            Assert.True(installer.IsInstalled("M1"));
            Assert.True(installer.IsModelInstalled());
            Assert.True(Directory.Exists(installer.OnnxRoot));

            // Unsafe ID is refused without touching installed files.
            var rmUnsafe = installer.Remove("../M1");
            Assert.False(rmUnsafe.Ok);
            Assert.True(installer.IsInstalled("M1"));

            // Removing the LAST style deletes both its style JSON and the shared models/onnx/ directory.
            var rmLast = installer.Remove("M1");
            Assert.True(rmLast.Ok, rmLast.Message);
            Assert.False(installer.IsInstalled("M1"));
            Assert.False(installer.IsModelInstalled());
            Assert.False(Directory.Exists(installer.OnnxRoot));
            Assert.False(Directory.Exists(installer.StylesRoot));
            Assert.Empty(installer.Installed());
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            cts.Dispose();
        }
    }

    [Fact]
    public async Task Failed_first_install_prunes_shared_onnx_files_on_clean_store()
    {
        var (_, routes) = MakeManifest(1, "F2");
        routes["/voice_styles/F2.json"] = Encoding.UTF8.GetBytes("CORRUPTED-WRONG-HASH");
        var (listener, port, cts, serverTask) = StartHttp(routes);
        try
        {
            var (manifest, _) = MakeManifest(port, "F2");
            var installer = new SupertonicVoiceInstaller(_root);
            var f2 = SupertonicVoiceInstaller.FindVoice(manifest, "F2")!;

            var res = await installer.InstallAsync(f2, manifest);
            Assert.False(res.Ok);
            Assert.False(installer.IsInstalled("F2"));
            Assert.False(installer.IsModelInstalled());
            Assert.False(Directory.Exists(installer.OnnxRoot), "Failed clean-store install must not strand shared ONNX files.");
            Assert.False(File.Exists(Path.Combine(installer.StylesRoot, "F2.json")));
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            cts.Dispose();
        }
    }
}
