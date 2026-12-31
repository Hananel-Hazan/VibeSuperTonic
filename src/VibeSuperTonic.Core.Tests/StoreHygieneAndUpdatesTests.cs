using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class StoreHygieneAndUpdatesTests : IDisposable
{
    private readonly string _root;

    public StoreHygieneAndUpdatesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"vst-hygiene-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---------------------------------------------------------------- StoreHygiene

    [Fact]
    public void StoreHygiene_removes_legacy_onnx_optimized_and_orphan_optcache_while_preserving_active()
    {
        string dataDir = Path.Combine(_root, "data");
        string modelsDir = Path.Combine(_root, "models");
        Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "onnx-optimized"));
        Directory.CreateDirectory(Path.Combine(modelsDir, ".optcache"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "bluetts", "voices"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "piper", "he_IL-shaul-phonikud"));

        // Active voices: bluetts:adam and piper:he_IL-shaul-phonikud
        File.WriteAllText(Path.Combine(modelsDir, "bluetts", "voices", "adam.json"), "{}");
        File.WriteAllText(Path.Combine(modelsDir, "piper", "he_IL-shaul-phonikud", "he_IL-shaul-phonikud.onnx"), "x");
        File.WriteAllText(Path.Combine(modelsDir, "piper", "he_IL-shaul-phonikud", "he_IL-shaul-phonikud.onnx.json"), "{}");

        // Legacy models/onnx-optimized keyed + unkeyed files (Supertonic is NOT installed)
        string legacyKeyed = Path.Combine(modelsDir, "onnx-optimized", "vocoder.optimized-x64-ee176a6ad0a9c7f2.onnx");
        string legacyUnkeyed = Path.Combine(modelsDir, "onnx-optimized", "vocoder.onnx");
        File.WriteAllBytes(legacyKeyed, new byte[2048]);
        File.WriteAllBytes(legacyUnkeyed, new byte[1024]);

        // .optcache: active bluetts + active piper + unknown future engine MUST stay; removed supertonic + removed kokoro + removed piper MUST go
        string activeBlue = Path.Combine(modelsDir, ".optcache", "bluetts-int8__vocoder.optimized-x64-aaaa.onnx");
        string activePiper = Path.Combine(modelsDir, ".optcache", "piper-he_IL-shaul-phonikud__he_IL-shaul-phonikud.optimized-x64-bbbb.onnx");
        string futureEngine = Path.Combine(modelsDir, ".optcache", "futureengine__model.optimized-x64-cccc.onnx");
        string orphanSuper = Path.Combine(modelsDir, ".optcache", "supertonic__vocoder.optimized-x64-dddd.onnx");
        string orphanKokoro = Path.Combine(modelsDir, ".optcache", "kokoro-fp32__model.optimized-x64-eeee.onnx");
        string orphanPiper = Path.Combine(modelsDir, ".optcache", "piper-en_US-old__en_US-old.optimized-x64-ffff.onnx");
        foreach (string p in new[] { activeBlue, activePiper, futureEngine, orphanSuper, orphanKokoro, orphanPiper })
            File.WriteAllBytes(p, new byte[512]);

        // Dry run first: must report all 5 targets without deleting anything
        var dry = StoreHygiene.Run(new StoreHygieneOptions(dataDir, modelsDir, DryRun: true));
        Assert.True(dry.DryRun);
        Assert.Equal(5, dry.Items.Count);
        Assert.All(dry.Items, i => Assert.False(i.Removed));
        Assert.True(File.Exists(legacyKeyed));
        Assert.True(File.Exists(orphanSuper));

        // Real run
        var clean = StoreHygiene.Run(new StoreHygieneOptions(dataDir, modelsDir, DryRun: false));
        Assert.False(clean.DryRun);
        Assert.Equal(5, clean.Items.Count);
        Assert.All(clean.Items, i => Assert.True(i.Removed));
        Assert.False(Directory.Exists(Path.Combine(modelsDir, "onnx-optimized")));
        Assert.False(File.Exists(orphanSuper));
        Assert.False(File.Exists(orphanKokoro));
        Assert.False(File.Exists(orphanPiper));

        // Active + unknown caches untouched
        Assert.True(File.Exists(activeBlue));
        Assert.True(File.Exists(activePiper));
        Assert.True(File.Exists(futureEngine));
    }

    [Fact]
    public void StoreHygiene_cleans_orphan_bluetts_renikud_and_cloner_optcache_when_packs_absent_and_preserves_when_present()
    {
        string dataDir = Path.Combine(_root, "data-bt");
        string modelsDir = Path.Combine(_root, "models-bt");
        string optCacheDir = Path.Combine(modelsDir, ".optcache");
        string blueDir = Path.Combine(modelsDir, "bluetts");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(optCacheDir);
        Directory.CreateDirectory(Path.Combine(blueDir, "voices"));

        // Seed active BlueTTS voice + core files WITHOUT renikud/model_int8.onnx or reference_encoder.onnx.
        File.WriteAllText(Path.Combine(blueDir, "voices", "v1.json"), "{}");
        foreach (string f in new[] { "duration_predictor_style.onnx", "text_encoder.onnx", "vector_estimator.int8.onnx", "vocoder.onnx", "tts.json", "vocab.json" })
            File.WriteAllText(Path.Combine(blueDir, f), "{}");

        string coreCache = Path.Combine(optCacheDir, "bluetts-int8__vocoder.optimized-x64-1.onnx");
        string renikudCache = Path.Combine(optCacheDir, "bluetts-renikud__model_int8.optimized-x64-1.onnx");
        string clonerCache = Path.Combine(optCacheDir, "bluetts-cloner__reference_encoder.optimized-x64-1.onnx");
        foreach (string p in new[] { coreCache, renikudCache, clonerCache })
            File.WriteAllBytes(p, new byte[256]);

        var missingRun = StoreHygiene.Run(new StoreHygieneOptions(dataDir, modelsDir, DryRun: false));
        Assert.True(File.Exists(coreCache));
        Assert.False(File.Exists(renikudCache), "bluetts-renikud optcache should be deleted when renikud/model_int8.onnx is absent.");
        Assert.False(File.Exists(clonerCache), "bluetts-cloner optcache should be deleted when reference_encoder.onnx is absent.");
        Assert.Equal(2, missingRun.Items.Count(i => i.Category == "orphan-optcache"));

        // Positive case: when renikud/model_int8.onnx and reference_encoder.onnx exist, both caches are preserved.
        Directory.CreateDirectory(Path.Combine(blueDir, "renikud"));
        File.WriteAllBytes(Path.Combine(blueDir, "renikud", "model_int8.onnx"), new byte[64]);
        File.WriteAllBytes(Path.Combine(blueDir, "reference_encoder.onnx"), new byte[64]);
        File.WriteAllBytes(renikudCache, new byte[256]);
        File.WriteAllBytes(clonerCache, new byte[256]);

        var presentRun = StoreHygiene.Run(new StoreHygieneOptions(dataDir, modelsDir, DryRun: false));
        Assert.True(File.Exists(coreCache));
        Assert.True(File.Exists(renikudCache));
        Assert.True(File.Exists(clonerCache));
        Assert.DoesNotContain(presentRun.Items, i => i.Category == "orphan-optcache");
    }

    [Fact]
    public void StoreHygiene_caps_settings_backups_cleans_old_logs_temps_and_stale_gpu_guard()
    {
        DateTime now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        string dataDir = Path.Combine(_root, "data");
        string modelsDir = Path.Combine(_root, "models");
        Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
        Directory.CreateDirectory(modelsDir);

        File.WriteAllText(Path.Combine(dataDir, "logs", "daemon.log"), "active");
        string oldRootLog = Path.Combine(dataDir, "daemon.log");
        File.WriteAllText(oldRootLog, "old");
        File.SetLastWriteTimeUtc(oldRootLog, now.AddDays(-10));

        string oldTmp = Path.Combine(dataDir, "foo.tmp");
        string freshTmp = Path.Combine(dataDir, "fresh.tmp");
        File.WriteAllText(oldTmp, "old");
        File.WriteAllText(freshTmp, "new");
        File.SetLastWriteTimeUtc(oldTmp, now.AddHours(-3));
        File.SetLastWriteTimeUtc(freshTmp, now.AddMinutes(-5));

        string freshPart = Path.Combine(modelsDir, "download.onnx.part");
        string ancientPart = Path.Combine(modelsDir, "abandoned.onnx.part");
        File.WriteAllText(freshPart, "resume-me");
        File.WriteAllText(ancientPart, "dead");
        File.SetLastWriteTimeUtc(freshPart, now.AddDays(-2));
        File.SetLastWriteTimeUtc(ancientPart, now.AddDays(-20));

        // 4 settings backups -> keep newest 2
        for (int i = 1; i <= 4; i++)
        {
            string b = Path.Combine(dataDir, $"settings.json.bak-20260{i}");
            File.WriteAllText(b, "{}");
            File.SetLastWriteTimeUtc(b, now.AddDays(-10 + i));
        }

        string guard = Path.Combine(dataDir, "gpu-guard.json");
        File.WriteAllText(guard, "{}");

        // When Provider == "cpu", gpu-guard must NOT be deleted (user/script still pinned to cpu)
        var cpuRun = StoreHygiene.Run(new StoreHygieneOptions(
            dataDir, modelsDir, DryRun: true, GpuHealthy: true, ConfiguredProvider: "cpu", UtcNow: now));
        Assert.DoesNotContain(cpuRun.Items, i => i.Category == "stale-gpu-guard");

        // When GPU is healthy and Provider == "auto", gpu-guard IS cleaned along with old files
        var report = StoreHygiene.Run(new StoreHygieneOptions(
            dataDir, modelsDir, DryRun: false, GpuHealthy: true, ConfiguredProvider: "auto",
            MaxSettingsBackups: 2, UtcNow: now));

        Assert.False(File.Exists(oldRootLog));
        Assert.False(File.Exists(oldTmp));
        Assert.True(File.Exists(freshTmp));
        Assert.True(File.Exists(freshPart));
        Assert.False(File.Exists(ancientPart));
        Assert.False(File.Exists(guard));
        Assert.False(File.Exists(Path.Combine(dataDir, "settings.json.bak-202601")));
        Assert.False(File.Exists(Path.Combine(dataDir, "settings.json.bak-202602")));
        Assert.True(File.Exists(Path.Combine(dataDir, "settings.json.bak-202603")));
        Assert.True(File.Exists(Path.Combine(dataDir, "settings.json.bak-202604")));
        Assert.Contains(report.Items, i => i.Category == "stale-gpu-guard");
    }

    [Fact]
    public void StoreHygiene_rollback_backup_guard_refuses_unmarked_files_and_other_directories()
    {
        string appDir = Path.Combine(_root, "apps");
        string otherDir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(otherDir);

        string appImage = Path.Combine(appDir, "VibeSuperTonic.AppImage");
        string validBak = Path.Combine(appDir, "VibeSuperTonic.AppImage.vst-bak-0.4.0");
        string manualBak = Path.Combine(appDir, "VibeSuperTonic-manual.AppImage.bak");
        string outsideBak = Path.Combine(otherDir, "VibeSuperTonic.AppImage.vst-bak-0.4.0");
        foreach (string f in new[] { appImage, validBak, manualBak, outsideBak })
            File.WriteAllText(f, "data");

        // Tampered state pointing to manualBak (missing .vst-bak- marker): refused
        StoreHygiene.Run(new StoreHygieneOptions(
            _root, _root, CleanRollbackBackup: true,
            AppImageFile: appImage, PendingRollbackBackupPath: manualBak));
        Assert.True(File.Exists(manualBak));

        // Tampered state pointing outside appDir: refused
        StoreHygiene.Run(new StoreHygieneOptions(
            _root, _root, CleanRollbackBackup: true,
            AppImageFile: appImage, PendingRollbackBackupPath: outsideBak));
        Assert.True(File.Exists(outsideBak));

        // Exact updater-created backup in appDir: removed
        var res = StoreHygiene.Run(new StoreHygieneOptions(
            _root, _root, CleanRollbackBackup: true,
            AppImageFile: appImage, PendingRollbackBackupPath: validBak));
        Assert.False(File.Exists(validBak));
        Assert.True(File.Exists(appImage));
        Assert.Single(res.Items, i => i.Category == "update-rollback-backup");
    }

    [Fact]
    public void StoreHygiene_cleans_superseded_update_archives_and_abandoned_temps_while_keeping_newer_and_user_files()
    {
        DateTime now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        string dataDir = Path.Combine(_root, "data");
        string updatesDir = Path.Combine(dataDir, "updates");
        Directory.CreateDirectory(updatesDir);

        string olderWin = Path.Combine(updatesDir, "VibeSuperTonic-0.3.2-win.zip");
        string currentWin = Path.Combine(updatesDir, "VibeSuperTonic-0.4.0-win.zip");
        string currentLinux = Path.Combine(updatesDir, "VibeSuperTonic-0.4.0-linux-x64.tar.gz");
        string newerWin = Path.Combine(updatesDir, "VibeSuperTonic-0.5.0-win.zip");
        string unrelatedUserFile = Path.Combine(updatesDir, "my-notes.zip");
        string oldTmp = Path.Combine(updatesDir, ".vst-update-123.tmp");
        string freshTmp = Path.Combine(updatesDir, ".vst-update-456.tmp");

        foreach (string p in new[] { olderWin, currentWin, currentLinux, newerWin, unrelatedUserFile, oldTmp, freshTmp })
            File.WriteAllBytes(p, new byte[256]);
        File.SetLastWriteTimeUtc(oldTmp, now.AddHours(-2));
        File.SetLastWriteTimeUtc(freshTmp, now.AddMinutes(-5));

        // Dry run reports all 4 targets (3 superseded archives + 1 old temp) without deleting
        var dry = StoreHygiene.Run(new StoreHygieneOptions(
            dataDir, _root, DryRun: true, UtcNow: now, CurrentVersion: "0.4.0"));
        Assert.Equal(4, dry.Items.Count);
        Assert.Equal(3, dry.Items.Count(i => i.Category == "superseded-update-archive"));
        Assert.Single(dry.Items, i => i.Category == "abandoned-update-temp");
        Assert.True(File.Exists(olderWin));
        Assert.True(File.Exists(currentWin));

        // Without CurrentVersion, only old temp is touched (never deletes archives blind)
        var noVer = StoreHygiene.Run(new StoreHygieneOptions(
            dataDir, _root, DryRun: true, UtcNow: now, CurrentVersion: null));
        Assert.Single(noVer.Items);
        Assert.Equal("abandoned-update-temp", noVer.Items[0].Category);

        // Real run with CurrentVersion = 0.4.0 removes <= 0.4.0 archives + old temp, preserves newer + user file + fresh temp
        var clean = StoreHygiene.Run(new StoreHygieneOptions(
            dataDir, _root, DryRun: false, UtcNow: now, CurrentVersion: "0.4.0"));
        Assert.Equal(4, clean.Items.Count);
        Assert.False(File.Exists(olderWin));
        Assert.False(File.Exists(currentWin));
        Assert.False(File.Exists(currentLinux));
        Assert.False(File.Exists(oldTmp));
        Assert.True(File.Exists(newerWin));
        Assert.True(File.Exists(unrelatedUserFile));
        Assert.True(File.Exists(freshTmp));
    }

    // ---------------------------------------------------------------- UpdateVersion

    [Theory]
    [InlineData("v0.4.1", "0.4.0", true)]
    [InlineData("0.4.0", "0.4.0", false)]
    [InlineData("0.3.2", "0.4.0", false)]
    [InlineData("0.4.0", "0.4.0-rc.1", true)]
    [InlineData("0.4.0-rc.1", "0.4.0", false)]
    [InlineData("0.4.0-rc.10", "0.4.0-rc.2", true)]
    [InlineData("0.4.0+abc123", "0.4.0", false)]
    [InlineData("1.0.0", "0.99.99", true)]
    public void UpdateVersion_compares_semver_accurately(string candidate, string current, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, UpdateVersion.IsNewer(candidate, current));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3.4")]
    [InlineData("1.-2.3")]
    public void UpdateVersion_rejects_malformed_versions(string raw)
    {
        Assert.False(UpdateVersion.TryParse(raw, out _));
    }

    // ---------------------------------------------------------------- GitHubReleaseClient

    [Fact]
    public async Task GitHubReleaseClient_checks_latest_honors_etag_304_and_selects_assets()
    {
        string sha = new string('a', 64);
        string payload = $$"""
        {
          "tag_name": "v0.5.0",
          "name": "VibeSuperTonic 0.5.0",
          "body": "Fixes and improvements.",
          "html_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
          "prerelease": false,
          "draft": false,
          "published_at": "2026-12-30T10:00:00Z",
          "assets": [
            {
              "name": "VibeSuperTonic-0.5.0-x86_64.AppImage",
              "browser_download_url": "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
              "size": 60000000,
              "digest": "sha256:{{sha}}"
            },
            {
              "name": "VibeSuperTonic-0.5.0-evil.AppImage",
              "browser_download_url": "https://evil.example/payload.AppImage",
              "size": 100,
              "digest": "sha256:{{sha}}"
            }
          ]
        }
        """;

        int requests = 0;
        string? seenIfNoneMatch = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            requests++;
            if (req.Headers.TryGetValues("If-None-Match", out var vals))
                seenIfNoneMatch = vals.FirstOrDefault();

            if (seenIfNoneMatch == "\"etag-050\"")
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"etag-050\"");
            return resp;
        }));

        var (first, state1) = await GitHubReleaseClient.CheckLatestAsync(
            http, "0.4.0", InstallKind.LinuxAppImage, GitHubReleaseClient.DefaultRepository,
            includePrereleases: false, skippedVersion: null, new UpdateState(), Architecture.X64);

        Assert.True(first.Ok);
        Assert.True(first.UpdateAvailable);
        Assert.True(first.CanSelfUpdate);
        Assert.False(first.FromCache);
        Assert.Equal("0.5.0", first.LatestVersion);
        Assert.NotNull(first.Asset);
        Assert.Equal(sha, first.Asset!.Sha256);
        // Untrusted host asset must be stripped during parsing
        Assert.Single(state1.CachedRelease!.Assets);

        // Second check sends ETag and receives 304 -> reuses cached release cleanly
        var (second, _) = await GitHubReleaseClient.CheckLatestAsync(
            http, "0.4.0", InstallKind.LinuxAppImage, GitHubReleaseClient.DefaultRepository,
            includePrereleases: false, skippedVersion: "0.5.0", state1, Architecture.X64);

        Assert.Equal(2, requests);
        Assert.Equal("\"etag-050\"", seenIfNoneMatch);
        Assert.True(second.Ok);
        Assert.True(second.FromCache);
        Assert.True(second.Skipped);
    }

    [Fact]
    public async Task GitHubReleaseClient_download_verifies_sha256_and_deletes_on_mismatch()
    {
        byte[] goodBytes = Encoding.UTF8.GetBytes("real-appimage-bytes-here");
        string goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
        string badSha = new string('b', 64);

        using var http = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(goodBytes),
            }));

        string destGood = Path.Combine(_root, "good.tmp");
        var goodAsset = new ReleaseAssetInfo(
            "VibeSuperTonic-0.5.0-x86_64.AppImage",
            "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v0.5.0/VibeSuperTonic-0.5.0-x86_64.AppImage",
            goodBytes.Length, goodSha);
        var (ok, err) = await GitHubReleaseClient.DownloadVerifiedAssetAsync(http, goodAsset, destGood);
        Assert.True(ok, err);
        Assert.True(File.Exists(destGood));

        // Tampered digest MUST fail AND delete the temp file immediately
        string destBad = Path.Combine(_root, "bad.tmp");
        var badAsset = goodAsset with { Sha256 = badSha };
        var (badOk, badErr) = await GitHubReleaseClient.DownloadVerifiedAssetAsync(http, badAsset, destBad);
        Assert.False(badOk);
        Assert.Contains("SHA-256", badErr ?? "");
        Assert.False(File.Exists(destBad));

        // Untrusted URL MUST be refused before touching disk
        string destEvil = Path.Combine(_root, "evil.tmp");
        var evilAsset = goodAsset with { DownloadUrl = "https://attacker.example/x.AppImage" };
        var (evilOk, evilErr) = await GitHubReleaseClient.DownloadVerifiedAssetAsync(http, evilAsset, destEvil);
        Assert.False(evilOk);
        Assert.Contains("untrusted", evilErr ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destEvil));
    }

    // ---------------------------------------------------------------- CtlArgs & AOT Protocol

    [Fact]
    public void CtlArgs_parses_update_and_hygiene_commands_and_rejects_invalid_flags()
    {
        var check = CtlArgs.Parse(["update", "check", "--force", "--json"]);
        Assert.Equal(CtlOutcome.Run, check.Outcome);
        Assert.Equal(RequestVerb.UpdateCheck, check.Verb);
        Assert.True(check.Force);
        Assert.True(check.AsJson);

        var apply = CtlArgs.Parse(["update", "apply", "--yes"]);
        Assert.Equal(CtlOutcome.Run, apply.Outcome);
        Assert.Equal(RequestVerb.UpdateApply, apply.Verb);
        Assert.True(apply.AcceptLicence);

        var hygiene = CtlArgs.Parse(["hygiene", "--dry-run"]);
        Assert.Equal(CtlOutcome.Run, hygiene.Outcome);
        Assert.Equal(RequestVerb.Hygiene, hygiene.Verb);
        Assert.True(hygiene.DryRun);

        var alias = CtlArgs.Parse(["cleanup"]);
        Assert.Equal(CtlOutcome.Run, alias.Outcome);
        Assert.Equal(RequestVerb.Hygiene, alias.Verb);

        Assert.Equal(CtlOutcome.Error, CtlArgs.Parse(["update"]).Outcome);
        Assert.Equal(CtlOutcome.Error, CtlArgs.Parse(["update", "bogus"]).Outcome);
        Assert.Equal(CtlOutcome.Error, CtlArgs.Parse(["status", "--dry-run"]).Outcome);
    }

    [Fact]
    public void ProtocolJson_registers_all_update_and_hygiene_types_for_NativeAOT()
    {
        Assert.NotNull(ProtocolJson.Default.GetTypeInfo(typeof(UpdateCheckResult)));
        Assert.NotNull(ProtocolJson.Default.GetTypeInfo(typeof(ReleaseAssetInfo)));
        Assert.NotNull(ProtocolJson.Default.GetTypeInfo(typeof(UpdateProgress)));
        Assert.NotNull(ProtocolJson.Default.GetTypeInfo(typeof(HygieneReport)));
        Assert.NotNull(ProtocolJson.Default.GetTypeInfo(typeof(HygieneItem)));

        var resp = new Response
        {
            Ok = true,
            Hygiene = new HygieneReport(true, [new HygieneItem("legacy-optcache", "/x", 1024, false, "test")], 1024, "would remove 1 file (1 KB)"),
            Update = new UpdateCheckResult(true, "0.4.0", InstallKind.LinuxAppImage, false, true, true, false, false, "0.5.0"),
        };
        string encoded = Protocol.Encode(resp);
        var decoded = Protocol.TryDecode<Response>(encoded);
        Assert.NotNull(decoded);
        Assert.Equal("0.5.0", decoded!.Update?.LatestVersion);
        Assert.Single(decoded.Hygiene!.Items);
    }

    [Fact]
    public void UpdateOptions_normalizes_invalid_values_and_preserves_unknown_keys()
    {
        var opts = new UpdateOptions { Mode = "INVALID", CheckIntervalHours = 0 };
        Assert.Equal(UpdateModes.Notify, opts.EffectiveMode);
        Assert.Equal(UpdateOptions.DefaultCheckIntervalHours, opts.EffectiveIntervalHours);

        string json = """{"Mode":"auto","CheckIntervalHours":72,"FutureFlag":true}""";
        var parsed = JsonSerializer.Deserialize<UpdateOptions>(json);
        Assert.NotNull(parsed);
        Assert.Equal(UpdateModes.Auto, parsed!.EffectiveMode);
        Assert.Equal(72, parsed.EffectiveIntervalHours);
        Assert.NotNull(parsed.Extra);
        Assert.True(parsed.Extra!.ContainsKey("FutureFlag"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
