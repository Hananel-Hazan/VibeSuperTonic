using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Core.Updates;

/// <summary>How this installation was packaged, which determines how updates are applied.</summary>
public enum InstallKind
{
    Unknown,
    LinuxAppImage,
    LinuxTarball,
    LinuxSnap,
    LinuxFlatpak,
    WindowsZip,
}

/// <summary>One downloadable release asset from GitHub Releases.</summary>
public sealed record ReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long Size,
    string? Sha256);

/// <summary>Parsed GitHub release metadata cached in <c>data/update-state.json</c>.</summary>
public sealed record GitHubReleaseInfo(
    string TagName,
    string Version,
    string Name,
    string Notes,
    string HtmlUrl,
    bool Prerelease,
    string? PublishedUtc,
    IReadOnlyList<ReleaseAssetInfo> Assets);

/// <summary>Progress emitted during an update download/apply operation.</summary>
public sealed record UpdateProgress(
    string Stage,
    long BytesReceived = 0,
    long BytesTotal = 0,
    string? Message = null);

/// <summary>Result of checking GitHub Releases against the running version.</summary>
public sealed record UpdateCheckResult(
    bool Ok,
    string CurrentVersion,
    InstallKind InstallKind,
    bool ManagedExternally,
    bool CanSelfUpdate,
    bool UpdateAvailable,
    bool Skipped,
    bool FromCache,
    string? LatestVersion = null,
    string? ReleaseUrl = null,
    string? ReleaseNotes = null,
    string? PublishedUtc = null,
    bool Prerelease = false,
    ReleaseAssetInfo? Asset = null,
    string? CheckedUtc = null,
    string? StatusMessage = null,
    string? Error = null);

/// <summary>
/// Persisted update check and post-update cleanup state stored in
/// <c>data/update-state.json</c>.
/// </summary>
public sealed record UpdateState
{
    public string? LastCheckedUtc { get; init; }
    public string? ETag { get; init; }
    public string? CheckedEndpoint { get; init; }
    public GitHubReleaseInfo? CachedRelease { get; init; }
    public string? LastNotifiedVersion { get; init; }

    /// <summary>
    /// Exact path of the rollback AppImage backup (<c>*.vst-bak-*</c>) created
    /// by the self-updater, cleared automatically on the next clean boot unless
    /// <c>KeepRollbackBackup</c> is enabled.
    /// </summary>
    public string? PendingRollbackBackup { get; init; }

    /// <summary>Version we upgraded from; triggers automatic post-update hygiene on next start.</summary>
    public string? PendingCleanupFromVersion { get; init; }

    public string? LastUpdateAppliedUtc { get; init; }
    public string? LastUpdateFromVersion { get; init; }
    public string? LastSeenVersion { get; init; }
    public string? LastHygieneUtc { get; init; }
    public string? LastHygieneSummary { get; init; }
}

/// <summary>Atomic reader/writer for <c>data/update-state.json</c>.</summary>
public static class UpdateStateStore
{
    public const string FileName = "update-state.json";

    public static string PathIn(string dataDir) => Path.Combine(dataDir, FileName);

    public static UpdateState Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new UpdateState();
        try
        {
            if (!File.Exists(path)) return new UpdateState();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(stream, UpdateJsonContext.Default.UpdateState) ?? new UpdateState();
        }
        catch { return new UpdateState(); }
    }

    public static bool Save(string path, UpdateState state)
    {
        if (string.IsNullOrWhiteSpace(path) || state is null) return false;
        try
        {
            AtomicFile.Write(path,
                stream => JsonSerializer.Serialize(stream, state, UpdateJsonContext.Default.UpdateState));
            return true;
        }
        catch { return false; }
    }
}

// Raw GitHub REST API DTOs (source-generated for NativeAOT compatibility).
internal sealed class GitHubApiRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("published_at")] public string? PublishedAt { get; set; }
    [JsonPropertyName("assets")] public List<GitHubApiAsset>? Assets { get; set; }
}

internal sealed class GitHubApiAsset
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("digest")] public string? Digest { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UpdateState))]
[JsonSerializable(typeof(GitHubReleaseInfo))]
[JsonSerializable(typeof(ReleaseAssetInfo))]
[JsonSerializable(typeof(GitHubApiRelease))]
[JsonSerializable(typeof(List<GitHubApiRelease>))]
internal partial class UpdateJsonContext : JsonSerializerContext { }
