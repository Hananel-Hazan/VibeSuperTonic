using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class WindowsUpdateServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataDir;
    private readonly string _modelsDir;

    public WindowsUpdateServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"vst-win-upd-{Guid.NewGuid():N}");
        _dataDir = Path.Combine(_root, "data");
        _modelsDir = Path.Combine(_root, "models");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_modelsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task CheckAsync_selects_windows_zip_caches_result_and_honors_etag_304()
    {
        string sha = new string('c', 64);
        string releaseJson = $$"""
        {
          "tag_name": "v0.5.0",
          "name": "VibeSuperTonic 0.5.0",
          "body": "Windows update notes.",
          "html_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
          "prerelease": false,
          "draft": false,
          "published_at": "2026-12-30T10:00:00Z",
          "assets": [
            {
              "name": "VibeSuperTonic-0.5.0-x86_64.AppImage",
              "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
              "size": 50000000,
              "digest": "sha256:{{sha}}"
            },
            {
              "name": "VibeSuperTonic-0.5.0-win.zip",
              "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-win.zip",
              "size": 70000000,
              "digest": "sha256:{{sha}}"
            }
          ]
        }
        """;

        int httpCalls = 0;
        DateTime now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var opts = new UpdateOptions { Mode = UpdateModes.Notify, CheckIntervalHours = 24 };

        var svc = new WindowsUpdateService(
            dataDir: _dataDir,
            modelsRoot: _modelsDir,
            currentVersion: "0.4.0",
            getOptions: () => opts,
            log: _ => { },
            httpClientFactory: () => new HttpClient(new StubHandler(req =>
            {
                httpCalls++;
                if (req.Headers.TryGetValues("If-None-Match", out var vals)
                    && vals.FirstOrDefault() == "\"win-etag\"")
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json"),
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"win-etag\"");
                return resp;
            })),
            utcNow: () => now);

        var first = await svc.CheckAsync(force: false);
        Assert.True(first.Ok);
        Assert.True(first.UpdateAvailable);
        Assert.Equal(InstallKind.WindowsZip, first.InstallKind);
        Assert.False(first.CanSelfUpdate);
        Assert.Equal("VibeSuperTonic-0.5.0-win.zip", first.Asset?.Name);
        Assert.Equal(1, httpCalls);

        // Within 24h without force -> served from disk cache, zero network calls
        now = now.AddHours(2);
        var cached = await svc.CheckAsync(force: false);
        Assert.True(cached.FromCache);
        Assert.Equal(1, httpCalls);

        // Forced check sends ETag -> 304 NotModified reuses cached release
        var forced = await svc.CheckAsync(force: true);
        Assert.True(forced.Ok);
        Assert.True(forced.FromCache);
        Assert.Equal(2, httpCalls);
    }

    [Fact]
    public async Task DownloadVerifiedZipAsync_verifies_sha256_zip_header_and_rejects_tampered_or_unsafe_assets()
    {
        byte[] validZipBytes = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00];
        string validSha = Convert.ToHexString(SHA256.HashData(validZipBytes)).ToLowerInvariant();
        byte[] notZipBytes = Encoding.UTF8.GetBytes("<html>not a zip</html>");
        string notZipSha = Convert.ToHexString(SHA256.HashData(notZipBytes)).ToLowerInvariant();

        byte[] serveBytes = validZipBytes;
        var svc = new WindowsUpdateService(
            dataDir: _dataDir,
            modelsRoot: _modelsDir,
            currentVersion: "0.4.0",
            getOptions: () => new UpdateOptions(),
            log: _ => { },
            httpClientFactory: () => new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(serveBytes) })));

        // Valid ZIP + matching SHA-256 -> saved in data/updates
        var goodAsset = new ReleaseAssetInfo(
            "VibeSuperTonic-0.5.0-win.zip",
            "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-win.zip",
            validZipBytes.Length, validSha);
        var (ok, zipPath, err) = await svc.DownloadVerifiedZipAsync(goodAsset);
        Assert.True(ok, err);
        Assert.NotNull(zipPath);
        Assert.True(File.Exists(zipPath));

        // Bad SHA-256 -> refused, no temp files left behind
        var badShaAsset = goodAsset with { Name = "VibeSuperTonic-0.5.1-win.zip", Sha256 = new string('f', 64) };
        var (badShaOk, _, badShaErr) = await svc.DownloadVerifiedZipAsync(badShaAsset);
        Assert.False(badShaOk);
        Assert.Contains("SHA-256", badShaErr ?? "");
        Assert.Empty(Directory.GetFiles(svc.UpdatesDownloadDir, "*.tmp"));

        // Matching SHA-256 but non-ZIP payload -> refused by PK\x03\x04 magic check
        serveBytes = notZipBytes;
        var fakeZipAsset = goodAsset with
        {
            Name = "VibeSuperTonic-0.5.2-win.zip",
            Size = notZipBytes.Length,
            Sha256 = notZipSha,
        };
        var (fakeOk, _, fakeErr) = await svc.DownloadVerifiedZipAsync(fakeZipAsset);
        Assert.False(fakeOk);
        Assert.Contains("not a valid ZIP", fakeErr ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(svc.UpdatesDownloadDir, "VibeSuperTonic-0.5.2-win.zip")));
        Assert.Empty(Directory.GetFiles(svc.UpdatesDownloadDir, "*.tmp"));

        // Path traversal asset name -> refused before network
        var evilNameAsset = goodAsset with { Name = "..\\evil.zip" };
        var (evilOk, _, _) = await svc.DownloadVerifiedZipAsync(evilNameAsset);
        Assert.False(evilOk);
    }

    [Fact]
    public void RunStartupHygieneIfNeeded_cleans_legacy_cache_and_superseded_zips_on_version_upgrade()
    {
        DateTime now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.Combine(_modelsDir, StoreHygiene.LegacyOnnxOptimizedDirName));
        Directory.CreateDirectory(Path.Combine(_dataDir, "updates"));

        string legacyCache = Path.Combine(_modelsDir, StoreHygiene.LegacyOnnxOptimizedDirName, "vocoder.optimized-x64-1234.onnx");
        string installedZip = Path.Combine(_dataDir, "updates", "VibeSuperTonic-0.5.0-win.zip");
        string futureZip = Path.Combine(_dataDir, "updates", "VibeSuperTonic-0.6.0-win.zip");
        File.WriteAllBytes(legacyCache, new byte[1024]);
        File.WriteAllBytes(installedZip, new byte[2048]);
        File.WriteAllBytes(futureZip, new byte[2048]);

        // Pretend previous launch was 0.4.0; now running 0.5.0
        UpdateStateStore.Save(UpdateStateStore.PathIn(_dataDir), new UpdateState { LastSeenVersion = "0.4.0" });

        var svc = new WindowsUpdateService(
            dataDir: _dataDir,
            modelsRoot: _modelsDir,
            currentVersion: "0.5.0",
            getOptions: () => new UpdateOptions { AutoCleanupAfterUpdate = true },
            log: _ => { },
            utcNow: () => now);

        var report = svc.RunStartupHygieneIfNeeded();
        Assert.NotNull(report);
        Assert.Equal(2, report!.Items.Count);
        Assert.False(File.Exists(legacyCache));
        Assert.False(File.Exists(installedZip));
        Assert.True(File.Exists(futureZip));

        var savedState = UpdateStateStore.Load(svc.StatePath);
        Assert.Equal("0.5.0", savedState.LastSeenVersion);
        Assert.NotNull(savedState.LastHygieneUtc);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
