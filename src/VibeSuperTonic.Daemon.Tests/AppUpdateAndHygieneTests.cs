using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AppUpdateAndHygieneTests : IDisposable
{
    private readonly string _root;

    public AppUpdateAndHygieneTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"vst-daemon-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --------------------------------------------------------- APPIMAGE containment bug fix

    [Fact]
    public void DetectAppImageFile_ignores_inherited_APPIMAGE_from_another_AppImage_host()
    {
        const string antigravityImage = "/home/me/Applications/antigravity/antigravity";
        const string antigravityMount = "/tmp/.mount_antigremp1234";
        const string localBuildBase = "/home/me/repo/dist/release-linux/VibeSuperTonic";

        // Inherited from Antigravity while running a local tarball build -> MUST be null!
        Assert.Null(LinuxDataPaths.DetectAppImageFile(
            antigravityImage, antigravityMount, localBuildBase, _ => true));

        // Real VibeSuperTonic AppImage running from inside its own APPDIR -> accepted
        const string vstImage = "/home/me/Applications/VibeSuperTonic/VibeSuperTonic.AppImage";
        const string vstMount = "/tmp/.mount_VibeSu1234";
        const string vstBase = "/tmp/.mount_VibeSu1234/usr/lib/vibesupertonic";
        Assert.Equal(vstImage, LinuxDataPaths.DetectAppImageFile(
            vstImage, vstMount, vstBase, _ => true));

        // Harness that sets APPIMAGE without APPDIR -> still accepted
        Assert.Equal(vstImage, LinuxDataPaths.DetectAppImageFile(
            vstImage, null, "/tmp/harness-tree", _ => true));
    }

    // --------------------------------------------------------- Portable-home vst-ctl sync

    [Fact]
    public void SyncRealHomeClient_links_owned_duplicate_and_leaves_unrelated_binary_alone()
    {
        string appImage = Path.Combine(_root, "VibeSuperTonic.AppImage");
        string portableBin = Path.Combine(_root, "portable", ".local", "bin");
        string realHome = Path.Combine(_root, "realhome");
        string realBin = Path.Combine(realHome, ".local", "bin");
        Directory.CreateDirectory(portableBin);
        Directory.CreateDirectory(realBin);
        File.WriteAllText(appImage, "img");

        string portableCtl = Path.Combine(portableBin, "vst-ctl");
        File.WriteAllText(portableCtl, "new-ctl");

        // Case 1: unrelated binary without sidecar -> must NOT be replaced
        string realCtl = Path.Combine(realBin, "vst-ctl");
        File.WriteAllText(realCtl, "custom-user-script");
        Assert.Null(AppImageClient.SyncRealHomeClient(appImage, portableCtl, realHome));
        Assert.Null(new FileInfo(realCtl).LinkTarget);
        Assert.Equal("custom-user-script", File.ReadAllText(realCtl));

        // Case 2: owned duplicate copy with matching sidecar + old backup sidecar -> converted to symlink
        string realSidecar = Path.Combine(realBin, "vst-ctl.appimage");
        string oldBakSidecar = Path.Combine(realBin, "vst-ctl.appimage.bak-0.2.11");
        File.WriteAllText(realSidecar, appImage + "\n");
        File.WriteAllText(oldBakSidecar, "/old/image\n");

        string? note = AppImageClient.SyncRealHomeClient(appImage, portableCtl, realHome);
        Assert.NotNull(note);
        Assert.Equal(portableCtl, new FileInfo(realCtl).LinkTarget);
        Assert.False(File.Exists(realSidecar));
        Assert.False(File.Exists(oldBakSidecar));
    }

    // --------------------------------------------------------- Full AppImage update & post-update hygiene

    [Fact]
    public async Task AppUpdateService_applies_verified_AppImage_update_and_cleans_rollback_on_next_boot()
    {
        string dataDir = Path.Combine(_root, "data");
        string modelsDir = Path.Combine(_root, "models");
        string appDir = Path.Combine(_root, "app");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(modelsDir, "onnx-optimized"));
        Directory.CreateDirectory(appDir);

        string appImage = Path.Combine(appDir, "VibeSuperTonic.AppImage");
        byte[] oldBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 2, 3, 4];
        byte[] newBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 9, 8, 7, 6, 5];
        File.WriteAllBytes(appImage, oldBytes);
        File.WriteAllBytes(Path.Combine(modelsDir, "onnx-optimized", "vocoder.optimized-x64-1234.onnx"), new byte[1024]);
        File.WriteAllText(Path.Combine(dataDir, "gpu-guard.json"), "{}");

        string newSha = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        string releaseJson = $$"""
        {
          "tag_name": "v0.5.0",
          "name": "VibeSuperTonic 0.5.0",
          "body": "Release 0.5.0",
          "html_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
          "prerelease": false,
          "draft": false,
          "assets": [
            {
              "name": "VibeSuperTonic-0.5.0-x86_64.AppImage",
              "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
              "size": {{newBytes.Length}},
              "digest": "sha256:{{newSha}}"
            }
          ]
        }
        """;

        string? restartedImage = null;
        var opts = new UpdateOptions { AutoCleanupAfterUpdate = true, KeepRollbackBackup = false };
        var svcOld = new AppUpdateService(
            dataDir, modelsDir, "0.4.0",
            getOptions: () => opts,
            isGpuHealthy: () => true,
            getConfiguredProvider: () => "auto",
            isBusy: () => false,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: appImage,
            httpClientFactory: () => new HttpClient(new RouteHandler(releaseJson, newBytes)),
            probeAppImageVersion: (_, _) => Task.FromResult<(bool, string?, string?)>((true, "0.5.0", null)),
            triggerRestart: img => restartedImage = img);

        var applied = await svcOld.ApplyAppImageUpdateAsync(progress: null, force: false, CancellationToken.None);
        Assert.True(applied.Ok, applied.Error);
        Assert.Equal(appImage, restartedImage);
        Assert.Equal(newBytes, File.ReadAllBytes(appImage));

        // Rollback backup exists immediately after apply and is recorded in update-state.json
        string expectedBak = appImage + ".vst-bak-0.4.0";
        Assert.True(File.Exists(expectedBak));
        Assert.Equal(oldBytes, File.ReadAllBytes(expectedBak));
        var savedState = UpdateStateStore.Load(svcOld.StatePath);
        Assert.Equal(expectedBak, savedState.PendingRollbackBackup);
        Assert.Equal("0.4.0", savedState.PendingCleanupFromVersion);

        // Next boot on v0.5.0 runs startup hygiene -> removes rollback backup, legacy onnx-optimized, and stale gpu-guard
        var svcNew = new AppUpdateService(
            dataDir, modelsDir, "0.5.0",
            getOptions: () => opts,
            isGpuHealthy: () => true,
            getConfiguredProvider: () => "auto",
            isBusy: () => false,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: appImage);

        var installCheck = new InstallCheck([], [], [], FirstRun: false, PreviousVersion: "0.4.0");
        var hygiene = svcNew.RunStartupHygieneIfNeeded(installCheck);
        Assert.NotNull(hygiene);
        Assert.False(File.Exists(expectedBak));
        Assert.False(Directory.Exists(Path.Combine(modelsDir, "onnx-optimized")));
        Assert.False(File.Exists(Path.Combine(dataDir, "gpu-guard.json")));
        Assert.True(File.Exists(appImage));

        var postState = UpdateStateStore.Load(svcNew.StatePath);
        Assert.Null(postState.PendingRollbackBackup);
        Assert.Null(postState.PendingCleanupFromVersion);
    }

    [Fact]
    public async Task AppUpdateService_refuses_corrupt_or_mismatched_version_and_leaves_live_AppImage_untouched()
    {
        string dataDir = Path.Combine(_root, "data2");
        string modelsDir = Path.Combine(_root, "models2");
        string appDir = Path.Combine(_root, "app2");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);
        Directory.CreateDirectory(appDir);

        string appImage = Path.Combine(appDir, "VibeSuperTonic.AppImage");
        byte[] oldBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 1, 1, 1];
        byte[] newBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 2, 2, 2];
        File.WriteAllBytes(appImage, oldBytes);

        string sha = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        string releaseJson = $$"""
        {
          "tag_name": "v0.5.0",
          "html_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
          "assets": [{
            "name": "VibeSuperTonic-0.5.0-x86_64.AppImage",
            "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
            "size": {{newBytes.Length}},
            "digest": "sha256:{{sha}}"
          }]
        }
        """;

        // Probe reports wrong version (0.4.9 instead of 0.5.0) -> MUST refuse and clean temp!
        var svc = new AppUpdateService(
            dataDir, modelsDir, "0.4.0",
            getOptions: () => new UpdateOptions(),
            isGpuHealthy: () => false,
            getConfiguredProvider: () => "auto",
            isBusy: () => false,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: appImage,
            httpClientFactory: () => new HttpClient(new RouteHandler(releaseJson, newBytes)),
            probeAppImageVersion: (_, _) => Task.FromResult<(bool, string?, string?)>((true, "0.4.9", null)));

        var failed = await svc.ApplyAppImageUpdateAsync(progress: null, force: false, CancellationToken.None);
        Assert.False(failed.Ok);
        Assert.Contains("0.4.9", failed.Error ?? "");
        Assert.Equal(oldBytes, File.ReadAllBytes(appImage));
        Assert.Empty(Directory.GetFiles(appDir, "*.tmp"));

        // Busy daemon -> MUST refuse
        var busySvc = new AppUpdateService(
            dataDir, modelsDir, "0.4.0",
            getOptions: () => new UpdateOptions(),
            isGpuHealthy: () => false,
            getConfiguredProvider: () => "auto",
            isBusy: () => true,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: appImage,
            httpClientFactory: () => new HttpClient(new RouteHandler(releaseJson, newBytes)));

        var busy = await busySvc.ApplyAppImageUpdateAsync(progress: null, force: false, CancellationToken.None);
        Assert.False(busy.Ok);
        Assert.Contains("idle", busy.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    // --------------------------------------------------------- DaemonServer IPC round-trip

    [Fact]
    public async Task DaemonServer_serves_Hygiene_and_UpdateCheck_verbs_over_socket()
    {
        string dataDir = Path.Combine(_root, "ipc-data");
        string modelsDir = Path.Combine(_root, "ipc-models");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(modelsDir, "onnx-optimized"));
        File.WriteAllBytes(Path.Combine(modelsDir, "onnx-optimized", "vocoder.optimized-x64-abcd.onnx"), new byte[2048]);

        string runtimeDir = Path.Combine("/tmp", $"vst-upd-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(runtimeDir);
        string? prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtimeDir);

        string sockPath = Protocol.SocketPath();
        var cfg = new HostConfig(dataDir, modelsDir);
        using var synth = new FakeSynth();
        using var sink = new NullAudioSink();
        using var session = new SpeechSession(synth, sink);
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), cfg, synth, session);

        server.UpdateService = new AppUpdateService(
            dataDir, modelsDir, "0.4.0",
            getOptions: () => new UpdateOptions(),
            isGpuHealthy: () => false,
            getConfiguredProvider: () => "auto",
            isBusy: () => false,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: Path.Combine(_root, "fake.AppImage"));

        using var cts = new CancellationTokenSource();
        var runTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(sockPath);

            var dryResp = await SendOneAsync(sockPath, new Request { Verb = RequestVerb.Hygiene, DryRun = true });
            Assert.True(dryResp.Ok);
            Assert.NotNull(dryResp.Hygiene);
            Assert.True(dryResp.Hygiene!.DryRun);
            Assert.Single(dryResp.Hygiene.Items);

            var cleanResp = await SendOneAsync(sockPath, new Request { Verb = RequestVerb.Hygiene, DryRun = false });
            Assert.True(cleanResp.Ok);
            Assert.Single(cleanResp.Hygiene!.Items);
            Assert.False(Directory.Exists(Path.Combine(modelsDir, "onnx-optimized")));

            var cachedUpdate = await SendOneAsync(sockPath, new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
            Assert.True(cachedUpdate.Ok);
            Assert.NotNull(cachedUpdate.Update);
            Assert.Equal("0.4.0", cachedUpdate.Update!.CurrentVersion);
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch { }
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevRuntime);
            try { Directory.Delete(runtimeDir, recursive: true); } catch { }
        }
    }

    private static async Task WaitForSocketAsync(string sockPath)
    {
        for (int i = 0; i < 100; i++)
        {
            if (File.Exists(sockPath)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Socket {sockPath} did not appear");
    }

    private static async Task<Response> SendOneAsync(string sockPath, Request req)
    {
        using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await s.ConnectAsync(new UnixDomainSocketEndPoint(sockPath));
        await using var ns = new NetworkStream(s, ownsSocket: false);
        using var reader = new StreamReader(ns, Encoding.UTF8);
        await using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(Protocol.Encode(req));
        string? line = await reader.ReadLineAsync();
        return Protocol.TryDecode<Response>(line!)!;
    }

    private sealed class RouteHandler(string releaseJson, byte[] assetBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri.Contains("api.github.com", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(assetBytes),
            });
        }
    }

    private sealed class FakeSynth : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) => new short[240];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NullAudioSink : IAudioSink
    {
        public int SampleRate => 24000;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task DaemonServer_UpdateApplyAsync_streams_progress_before_final_response_without_SynchronizationContext()
    {
        string dataDir = Path.Combine(_root, "upd-ord-data");
        string modelsDir = Path.Combine(_root, "upd-ord-models");
        string appDir = Path.Combine(_root, "upd-ord-app");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);
        Directory.CreateDirectory(appDir);

        string appImage = Path.Combine(appDir, "VibeSuperTonic.AppImage");
        byte[] oldBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 0, 0, 0];
        byte[] newBytes = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 0, 0, 0];
        File.WriteAllBytes(appImage, oldBytes);
        string sha = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        string releaseJson = $$"""
        {
          "tag_name": "v0.5.0",
          "html_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
          "assets": [{
            "name": "VibeSuperTonic-0.5.0-x86_64.AppImage",
            "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
            "size": {{newBytes.Length}},
            "digest": "sha256:{{sha}}"
          }]
        }
        """;

        string runtimeDir = Path.Combine("/tmp", $"vst-upd-ord-{Guid.NewGuid():N}"[..22]);
        Directory.CreateDirectory(runtimeDir);
        string? prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtimeDir);

        var cfg = new HostConfig(dataDir, modelsDir);
        using var synth = new FakeSynth();
        using var sink = new NullAudioSink();
        using var session = new SpeechSession(synth, sink);
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), cfg, synth, session);
        server.UpdateService = new AppUpdateService(
            dataDir, modelsDir, "0.4.0",
            getOptions: () => new UpdateOptions(),
            isGpuHealthy: () => false,
            getConfiguredProvider: () => "auto",
            isBusy: () => false,
            log: _ => { },
            installKindOverride: InstallKind.LinuxAppImage,
            appImageFileOverride: appImage,
            httpClientFactory: () => new HttpClient(new RouteHandler(releaseJson, newBytes)),
            probeAppImageVersion: (_, _) => Task.FromResult<(bool, string?, string?)>((true, "0.5.0", null)),
            triggerRestart: _ => { });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.Bind();
        var runTask = server.RunAsync(cts.Token);
        try
        {
            var replies = new List<Response>();
            using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await s.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
                await using var ns = new NetworkStream(s, ownsSocket: false);
                using var reader = new StreamReader(ns, Encoding.UTF8);
                await using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.UpdateApply, AcceptLicence = true }));

                while (await reader.ReadLineAsync(cts.Token) is { } line)
                {
                    var r = Protocol.TryDecode<Response>(line)!;
                    replies.Add(r);
                    if (r.Update is not null || !r.Ok) break;
                }
            }

            Assert.True(replies.Count >= 2, "Expected UpdateProgress frames before final Update response.");
            for (int i = 0; i < replies.Count - 1; i++)
            {
                Assert.NotNull(replies[i].UpdateProgress);
                Assert.Null(replies[i].Update);
            }
            Assert.NotNull(replies[^1].Update);
            Assert.True(replies[^1].Ok, replies[^1].Error);
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch { }
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevRuntime);
            try { Directory.Delete(runtimeDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EngineExecutionCoordinator_IsGpuHealthy_reflects_live_latch_and_unlatch()
    {
        string dataDir = Path.Combine(_root, "gpu-health-data");
        string modelsDir = Path.Combine(_root, "gpu-health-models");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);

        var cfg = new HostConfig(dataDir, modelsDir);
        cfg.Reload(force: true);

        var coordinator = new EngineExecutionCoordinator(
            cfg, supertonicSwitcher: null, gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: null, log: _ => { });
        Assert.True(coordinator.IsGpuHealthy);

        coordinator.LatchEngineGpuOff(VoiceEngine.Kokoro, "CUDA error");
        Assert.False(coordinator.IsGpuHealthy);

        coordinator.UnlatchEngineGpu(VoiceEngine.Kokoro);
        Assert.True(coordinator.IsGpuHealthy);

        var unhealthyStartup = new EngineExecutionCoordinator(
            cfg, supertonicSwitcher: null, gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: "no GPU", log: _ => { });
        Assert.False(unhealthyStartup.IsGpuHealthy);
    }
}
