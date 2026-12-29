using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace VibeSuperTonic.Core.Updates;

/// <summary>
/// Checks GitHub Releases for newer versions of VibeSuperTonic and downloads
/// SHA-256 verified release assets.
///
/// <para><b>Security &amp; rate-limit invariants:</b></para>
/// <list type="bullet">
///   <item>Repository strings are validated strictly as <c>owner/repo</c>; only HTTPS
///   GitHub hosts (<c>api.github.com</c>, <c>github.com</c>,
///   <c>objects.githubusercontent.com</c>, <c>release-assets.githubusercontent.com</c>)
///   are accepted.</item>
///   <item>Uses HTTP <c>ETag</c> / <c>If-None-Match</c> so unchanged checks receive
///   <c>304 Not Modified</c>, which does not consume GitHub's 60/hour unauthenticated
///   rate limit.</item>
///   <item>Downloads require a valid 64-hex SHA-256 digest (from GitHub's asset
///   <c>digest</c> field), enforce a 512 MiB size ceiling, and delete the staging file
///   immediately on mismatch, cancellation, or error.</item>
/// </list>
/// </summary>
public static class GitHubReleaseClient
{
    public const string DefaultRepository = "Hananel-Hazan/VibeSuperTonic";
    public const long MaxDownloadBytes = 512L * 1024 * 1024;
    private const int MaxReleaseNotesChars = 4000;

    private static readonly string[] TrustedDownloadHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    ];

    public static string NormalizeRepository(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultRepository;
        string trimmed = raw.Trim();
        return IsValidRepository(trimmed) ? trimmed : DefaultRepository;
    }

    public static bool IsValidRepository(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo)) return false;
        string[] parts = repo.Trim().Split('/');
        if (parts.Length != 2) return false;
        return IsValidSlug(parts[0]) && IsValidSlug(parts[1]);

        static bool IsValidSlug(string s)
        {
            if (s.Length is 0 or > 100) return false;
            if (s[0] == '.' || s[^1] == '.' || s.Contains("..", StringComparison.Ordinal)) return false;
            foreach (char c in s)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
            return true;
        }
    }

    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return TrustedDownloadHosts.Any(h =>
            string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Parse a GitHub release asset <c>digest</c> string (<c>sha256:&lt;64-hex&gt;</c>)
    /// into lowercase hex, or null when missing or malformed.
    /// </summary>
    public static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string trimmed = digest.Trim();
        const string prefix = "sha256:";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string hex = trimmed[prefix.Length..].Trim();
        if (hex.Length != 64) return null;
        foreach (char c in hex)
        {
            bool isHex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex) return null;
        }
        return hex.ToLowerInvariant();
    }

    /// <summary>Select the asset matching <paramref name="kind"/> and <paramref name="arch"/>.</summary>
    public static ReleaseAssetInfo? SelectAsset(
        GitHubReleaseInfo? release,
        InstallKind kind,
        Architecture arch = Architecture.X64)
    {
        if (release?.Assets is not { Count: > 0 } assets) return null;

        string? suffix = kind switch
        {
            InstallKind.LinuxAppImage => arch == Architecture.Arm64 ? "-aarch64.AppImage" : "-x86_64.AppImage",
            InstallKind.LinuxTarball => arch == Architecture.Arm64 ? "-linux-arm64.tar.gz" : "-linux-x64.tar.gz",
            InstallKind.WindowsZip => "-win.zip",
            _ => null,
        };
        if (suffix is null) return null;

        return assets.FirstOrDefault(a =>
            a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && IsTrustedDownloadUrl(a.DownloadUrl));
    }

    /// <summary>Create an <see cref="HttpClient"/> configured for GitHub API requests.</summary>
    public static HttpClient CreateHttpClient(string currentVersion)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        string safeVer = string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0" : currentVersion.Trim();
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"VibeSuperTonic/{safeVer}");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>
    /// Fetch latest release info from GitHub (respecting <c>ETag</c> / <c>304 Not Modified</c>)
    /// and return both the updated <see cref="UpdateState"/> and evaluated <see cref="UpdateCheckResult"/>.
    /// </summary>
    public static async Task<(UpdateCheckResult Result, UpdateState NextState)> CheckLatestAsync(
        HttpClient http,
        string currentVersion,
        InstallKind installKind,
        string repository,
        bool includePrereleases,
        string? skippedVersion,
        UpdateState previousState,
        Architecture arch = Architecture.X64,
        DateTime? utcNow = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        DateTime now = utcNow ?? DateTime.UtcNow;
        string nowIso = now.ToString("O");
        string repo = NormalizeRepository(repository);
        string endpoint = includePrereleases
            ? $"https://api.github.com/repos/{repo}/releases?per_page=10"
            : $"https://api.github.com/repos/{repo}/releases/latest";

        bool managedExternally = installKind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak;

        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (!string.IsNullOrWhiteSpace(previousState.ETag)
            && string.Equals(previousState.CheckedEndpoint, endpoint, StringComparison.Ordinal)
            && previousState.CachedRelease is not null)
        {
            req.Headers.TryAddWithoutValidation("If-None-Match", previousState.ETag);
        }

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errResult = new UpdateCheckResult(
                Ok: false,
                CurrentVersion: currentVersion,
                InstallKind: installKind,
                ManagedExternally: managedExternally,
                CanSelfUpdate: false,
                UpdateAvailable: false,
                Skipped: false,
                FromCache: false,
                CheckedUtc: previousState.LastCheckedUtc,
                Error: $"could not reach GitHub: {ex.Message}");
            return (errResult, previousState);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotModified && previousState.CachedRelease is { } cached)
            {
                var next = previousState with { LastCheckedUtc = nowIso };
                var eval = Evaluate(cached, currentVersion, installKind, skippedVersion, arch, fromCache: true, nowIso);
                return (eval, next);
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                string resetHint = TryFormatRateLimitReset(resp);
                var errResult = new UpdateCheckResult(
                    Ok: false,
                    CurrentVersion: currentVersion,
                    InstallKind: installKind,
                    ManagedExternally: managedExternally,
                    CanSelfUpdate: false,
                    UpdateAvailable: false,
                    Skipped: false,
                    FromCache: false,
                    CheckedUtc: previousState.LastCheckedUtc,
                    Error: $"GitHub API rate limit reached{resetHint}. Try again later.");
                return (errResult, previousState);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var errResult = new UpdateCheckResult(
                    Ok: false,
                    CurrentVersion: currentVersion,
                    InstallKind: installKind,
                    ManagedExternally: managedExternally,
                    CanSelfUpdate: false,
                    UpdateAvailable: false,
                    Skipped: false,
                    FromCache: false,
                    CheckedUtc: previousState.LastCheckedUtc,
                    Error: $"GitHub returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
                return (errResult, previousState);
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            GitHubReleaseInfo? release = ParseReleaseResponse(json, includePrereleases);
            if (release is null)
            {
                var errResult = new UpdateCheckResult(
                    Ok: false,
                    CurrentVersion: currentVersion,
                    InstallKind: installKind,
                    ManagedExternally: managedExternally,
                    CanSelfUpdate: false,
                    UpdateAvailable: false,
                    Skipped: false,
                    FromCache: false,
                    CheckedUtc: nowIso,
                    Error: "GitHub returned no published release.");
                return (errResult, previousState with { LastCheckedUtc = nowIso });
            }

            string? etag = resp.Headers.ETag?.ToString();
            var updatedState = previousState with
            {
                LastCheckedUtc = nowIso,
                ETag = etag ?? previousState.ETag,
                CheckedEndpoint = endpoint,
                CachedRelease = release,
            };

            var result = Evaluate(release, currentVersion, installKind, skippedVersion, arch, fromCache: false, nowIso);
            return (result, updatedState);
        }
    }

    /// <summary>Evaluate a cached or freshly fetched release against the running install.</summary>
    public static UpdateCheckResult Evaluate(
        GitHubReleaseInfo release,
        string currentVersion,
        InstallKind installKind,
        string? skippedVersion,
        Architecture arch,
        bool fromCache,
        string? checkedUtc)
    {
        bool managedExternally = installKind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak;
        bool newer = UpdateVersion.IsNewer(release.Version, currentVersion);
        bool skipped = newer
            && !string.IsNullOrWhiteSpace(skippedVersion)
            && UpdateVersion.TryParse(skippedVersion, out var skipVer)
            && UpdateVersion.TryParse(release.Version, out var relVer)
            && relVer!.CompareTo(skipVer!) == 0;

        ReleaseAssetInfo? asset = SelectAsset(release, installKind, arch);
        bool canSelfUpdate = installKind == InstallKind.LinuxAppImage
            && asset is not null
            && !string.IsNullOrWhiteSpace(asset.Sha256);

        string status;
        if (!newer)
            status = $"Up to date ({currentVersion}; latest on GitHub is {release.Version}).";
        else if (managedExternally)
            status = $"Version {release.Version} is out on GitHub. This install is managed by {(installKind == InstallKind.LinuxSnap ? "Snap" : "Flatpak")}.";
        else if (skipped)
            status = $"Version {release.Version} is available (currently skipped).";
        else if (canSelfUpdate)
            status = $"Version {release.Version} is available and ready to install.";
        else
            status = $"Version {release.Version} is available on GitHub.";

        return new UpdateCheckResult(
            Ok: true,
            CurrentVersion: currentVersion,
            InstallKind: installKind,
            ManagedExternally: managedExternally,
            CanSelfUpdate: canSelfUpdate,
            UpdateAvailable: newer,
            Skipped: skipped,
            FromCache: fromCache,
            LatestVersion: release.Version,
            ReleaseUrl: release.HtmlUrl,
            ReleaseNotes: release.Notes,
            PublishedUtc: release.PublishedUtc,
            Prerelease: release.Prerelease,
            Asset: asset,
            CheckedUtc: checkedUtc,
            StatusMessage: status);
    }

    /// <summary>
    /// Download <paramref name="asset"/> into <paramref name="destinationTempPath"/> and verify
    /// its SHA-256 hash against <see cref="ReleaseAssetInfo.Sha256"/>. Deletes the temp file on
    /// any failure or mismatch.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> DownloadVerifiedAssetAsync(
        HttpClient http,
        ReleaseAssetInfo asset,
        string destinationTempPath,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationTempPath);

        if (!IsTrustedDownloadUrl(asset.DownloadUrl))
            return (false, $"refusing untrusted download URL: {asset.DownloadUrl}");

        string? expectedSha = asset.Sha256?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(expectedSha) || expectedSha.Length != 64)
            return (false, $"refusing unverified update asset '{asset.Name}': missing SHA-256 digest from GitHub");

        if (asset.Size > MaxDownloadBytes)
            return (false, $"asset '{asset.Name}' exceeds the {MaxDownloadBytes / (1024 * 1024)} MB safety limit");

        try
        {
            using var resp = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, $"download failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");

            // Re-check final redirected URI host so a redirect can never escape GitHub CDN hosts.
            if (resp.RequestMessage?.RequestUri is { } finalUri && !IsTrustedDownloadUrl(finalUri.AbsoluteUri))
                return (false, $"refusing redirect to untrusted host: {finalUri.Host}");

            long total = resp.Content.Headers.ContentLength ?? asset.Size;
            if (total > MaxDownloadBytes)
                return (false, $"download size exceeds the {MaxDownloadBytes / (1024 * 1024)} MB safety limit");

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(destinationTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                long lastReported = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > MaxDownloadBytes)
                    {
                        TryDelete(destinationTempPath);
                        return (false, $"download exceeded the {MaxDownloadBytes / (1024 * 1024)} MB safety limit");
                    }

                    sha.AppendData(buffer, 0, read);
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    if (progress is not null && (received - lastReported >= 512 * 1024 || received == total))
                    {
                        lastReported = received;
                        progress.Report(new UpdateProgress("downloading", received, total));
                    }
                }
            }

            string actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
            {
                TryDelete(destinationTempPath);
                return (false, $"SHA-256 verification failed for {asset.Name} (expected {expectedSha[..12]}..., got {actualSha[..12]}...)");
            }

            progress?.Report(new UpdateProgress("verified", total, total, "SHA-256 verified"));
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(destinationTempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(destinationTempPath);
            return (false, $"download failed: {ex.Message}");
        }
    }

    internal static GitHubReleaseInfo? ParseReleaseResponse(string json, bool includePrereleases)
    {
        try
        {
            if (!includePrereleases)
            {
                var single = JsonSerializer.Deserialize(json, UpdateJsonContext.Default.GitHubApiRelease);
                return ToReleaseInfo(single);
            }

            var list = JsonSerializer.Deserialize(json, UpdateJsonContext.Default.ListGitHubApiRelease);
            if (list is null || list.Count == 0) return null;

            GitHubReleaseInfo? best = null;
            UpdateVersion? bestVer = null;
            foreach (var raw in list)
            {
                if (raw.Draft) continue;
                var info = ToReleaseInfo(raw);
                if (info is null || !UpdateVersion.TryParse(info.Version, out var parsed)) continue;
                if (bestVer is null || parsed!.IsNewerThan(bestVer))
                {
                    best = info;
                    bestVer = parsed;
                }
            }
            return best;
        }
        catch { return null; }
    }

    private static GitHubReleaseInfo? ToReleaseInfo(GitHubApiRelease? raw)
    {
        if (raw is null || raw.Draft || string.IsNullOrWhiteSpace(raw.TagName)) return null;
        if (!UpdateVersion.TryParse(raw.TagName, out var ver) || ver is null) return null;

        string htmlUrl = raw.HtmlUrl?.Trim() ?? "";
        if (!string.IsNullOrEmpty(htmlUrl)
            && (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var u)
                || !string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(u.Host, "github.com", StringComparison.OrdinalIgnoreCase)))
        {
            htmlUrl = "";
        }

        string notes = (raw.Body ?? "").Trim();
        if (notes.Length > MaxReleaseNotesChars)
            notes = notes[..MaxReleaseNotesChars] + "\n…";

        var assets = new List<ReleaseAssetInfo>();
        if (raw.Assets is not null)
        {
            foreach (var a in raw.Assets)
            {
                if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
                    continue;
                if (!IsTrustedDownloadUrl(a.BrowserDownloadUrl))
                    continue;
                assets.Add(new ReleaseAssetInfo(
                    Name: a.Name.Trim(),
                    DownloadUrl: a.BrowserDownloadUrl.Trim(),
                    Size: Math.Max(0, a.Size),
                    Sha256: ParseSha256Digest(a.Digest)));
            }
        }

        return new GitHubReleaseInfo(
            TagName: raw.TagName.Trim(),
            Version: ver.Normalized,
            Name: string.IsNullOrWhiteSpace(raw.Name) ? raw.TagName.Trim() : raw.Name.Trim(),
            Notes: notes,
            HtmlUrl: htmlUrl,
            Prerelease: raw.Prerelease,
            PublishedUtc: raw.PublishedAt,
            Assets: assets);
    }

    private static string TryFormatRateLimitReset(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var vals)
            && long.TryParse(vals.FirstOrDefault(), out long unixSec))
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime();
            return $" (resets at {dt:HH:mm})";
        }
        return "";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
