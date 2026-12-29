using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Launcher;

/// <summary>
/// Windows Control Panel coordinator for GitHub release checks, SHA-256 verified
/// portable ZIP downloads, and automatic post-update store hygiene.
///
/// <para>Shares <see cref="GitHubReleaseClient"/>, <see cref="StoreHygiene"/>,
/// <see cref="UpdateOptions"/>, and <c>data\update-state.json</c> with the Linux
/// daemon so portable folders shared across OSes keep one consistent state.</para>
/// </summary>
internal sealed class WindowsUpdateService
{
    private readonly string _dataDir;
    private readonly string _modelsRoot;
    private readonly string _currentVersion;
    private readonly Func<UpdateOptions> _getOptions;
    private readonly Action<string> _log;
    private readonly Func<HttpClient> _httpFactory;
    private readonly Func<DateTime> _utcNow;

    public string StatePath => UpdateStateStore.PathIn(_dataDir);
    public string UpdatesDownloadDir => Path.Combine(_dataDir, "updates");

    public WindowsUpdateService(
        string? dataDir = null,
        string? modelsRoot = null,
        string? currentVersion = null,
        Func<UpdateOptions>? getOptions = null,
        Action<string>? log = null,
        Func<HttpClient>? httpClientFactory = null,
        Func<DateTime>? utcNow = null)
    {
        _dataDir = dataDir ?? DataPaths.DataDir;
        _modelsRoot = modelsRoot ?? Path.Combine(DataPaths.BaseDir, "models");
        _currentVersion = currentVersion ?? VersionInfo.Own();
        _getOptions = getOptions ?? (() => EngineSettingsRegistry.Load().Updates ?? new UpdateOptions());
        _log = log ?? DiagLog.Write;
        _httpFactory = httpClientFactory ?? (() => GitHubReleaseClient.CreateHttpClient(_currentVersion));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Run post-update hygiene automatically when the installed version changed
    /// since the last launch, or when legacy cache / superseded update archives exist.
    /// </summary>
    public HygieneReport? RunStartupHygieneIfNeeded()
    {
        var opts = _getOptions();
        var state = UpdateStateStore.Load(StatePath);
        bool versionChanged = !string.IsNullOrWhiteSpace(state.LastSeenVersion)
            && !string.Equals(state.LastSeenVersion, _currentVersion, StringComparison.Ordinal);

        if (!opts.AutoCleanupAfterUpdate)
        {
            if (!string.Equals(state.LastSeenVersion, _currentVersion, StringComparison.Ordinal))
                UpdateStateStore.Save(StatePath, state with { LastSeenVersion = _currentVersion });
            return null;
        }

        bool hasLegacyCache = Directory.Exists(Path.Combine(_modelsRoot, StoreHygiene.LegacyOnnxOptimizedDirName));
        bool hasUpdatesDir = Directory.Exists(UpdatesDownloadDir);

        if (!versionChanged && !hasLegacyCache && !hasUpdatesDir)
        {
            if (!string.Equals(state.LastSeenVersion, _currentVersion, StringComparison.Ordinal))
                UpdateStateStore.Save(StatePath, state with { LastSeenVersion = _currentVersion });
            return null;
        }

        var report = StoreHygiene.Run(new StoreHygieneOptions(
            DataDir: _dataDir,
            ModelsRoot: _modelsRoot,
            DryRun: false,
            UtcNow: _utcNow(),
            CurrentVersion: _currentVersion));

        UpdateStateStore.Save(StatePath, state with
        {
            LastSeenVersion = _currentVersion,
            PendingCleanupFromVersion = null,
            LastHygieneUtc = _utcNow().ToString("O"),
            LastHygieneSummary = report.Summary,
        });

        if (report.Items.Count > 0)
            _log($"hygiene: {report.Summary}");

        return report;
    }

    /// <summary>Run store hygiene on demand (or preview with <paramref name="dryRun"/>).</summary>
    public HygieneReport RunHygiene(bool dryRun)
    {
        var report = StoreHygiene.Run(new StoreHygieneOptions(
            DataDir: _dataDir,
            ModelsRoot: _modelsRoot,
            DryRun: dryRun,
            UtcNow: _utcNow(),
            CurrentVersion: _currentVersion));

        if (!dryRun)
        {
            var state = UpdateStateStore.Load(StatePath);
            UpdateStateStore.Save(StatePath, state with
            {
                LastSeenVersion = _currentVersion,
                LastHygieneUtc = _utcNow().ToString("O"),
                LastHygieneSummary = report.Summary,
            });
            if (report.Items.Count > 0)
                _log($"hygiene: {report.Summary}");
        }

        return report;
    }

    /// <summary>Return last cached evaluation without touching the network.</summary>
    public UpdateCheckResult? CachedSnapshot()
    {
        var opts = _getOptions();
        var state = UpdateStateStore.Load(StatePath);
        if (state.CachedRelease is not { } cached) return null;
        return GitHubReleaseClient.Evaluate(
            cached, _currentVersion, InstallKind.WindowsZip, opts.SkippedVersion,
            Architecture.X64, fromCache: true, state.LastCheckedUtc);
    }

    /// <summary>
    /// Check GitHub Releases (reusing cached result inside <see cref="UpdateOptions.EffectiveIntervalHours"/>
    /// unless <paramref name="force"/> is true).
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct = default)
    {
        var opts = _getOptions();
        var state = UpdateStateStore.Load(StatePath);
        DateTime now = _utcNow();
        string repo = GitHubReleaseClient.NormalizeRepository(opts.Repository);
        string expectedEndpoint = opts.IncludePrereleases
            ? $"https://api.github.com/repos/{repo}/releases?per_page=10"
            : $"https://api.github.com/repos/{repo}/releases/latest";

        if (!force
            && state.CachedRelease is { } cached
            && string.Equals(state.CheckedEndpoint, expectedEndpoint, StringComparison.Ordinal)
            && DateTime.TryParse(state.LastCheckedUtc, out var lastChecked)
            && now - lastChecked.ToUniversalTime() < TimeSpan.FromHours(opts.EffectiveIntervalHours))
        {
            return GitHubReleaseClient.Evaluate(
                cached, _currentVersion, InstallKind.WindowsZip, opts.SkippedVersion,
                Architecture.X64, fromCache: true, state.LastCheckedUtc);
        }

        using var http = _httpFactory();
        var (result, nextState) = await GitHubReleaseClient.CheckLatestAsync(
            http,
            _currentVersion,
            InstallKind.WindowsZip,
            repo,
            opts.IncludePrereleases,
            opts.SkippedVersion,
            state,
            Architecture.X64,
            now,
            ct).ConfigureAwait(false);

        UpdateStateStore.Save(StatePath, nextState with { LastSeenVersion = _currentVersion });
        return result;
    }

    /// <summary>
    /// Download and SHA-256 verify the Windows portable ZIP into <see cref="UpdatesDownloadDir"/>.
    /// Returns the verified final ZIP path on success; deletes any temp file on mismatch or failure.
    /// </summary>
    public async Task<(bool Ok, string? ZipPath, string? Error)> DownloadVerifiedZipAsync(
        ReleaseAssetInfo asset,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);

        if (!StorePath.IsSafeFileName(asset.Name)
            || !asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, $"refusing unsafe update asset name '{asset.Name}'");
        }

        Directory.CreateDirectory(UpdatesDownloadDir);
        string? finalPath = StorePath.Under(UpdatesDownloadDir, asset.Name);
        if (finalPath is null)
            return (false, null, $"update archive path '{asset.Name}' escapes updates folder");

        string tempPath = Path.Combine(
            UpdatesDownloadDir,
            $"{StoreHygiene.UpdateTempPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");

        try
        {
            using var http = _httpFactory();
            var (ok, err) = await GitHubReleaseClient.DownloadVerifiedAssetAsync(
                http, asset, tempPath, progress, ct).ConfigureAwait(false);
            if (!ok)
                return (false, null, err ?? "download failed");

            // Basic ZIP magic check (PK\x03\x04) before publishing.
            if (!HasZipHeader(tempPath))
            {
                TryDelete(tempPath);
                return (false, null, $"downloaded file '{asset.Name}' is not a valid ZIP archive");
            }

            File.Move(tempPath, finalPath, overwrite: true);
            tempPath = "";
            _log($"update: downloaded and verified {finalPath}");
            return (true, finalPath, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            return (false, null, ex.Message);
        }
    }

    private static bool HasZipHeader(string path)
    {
        try
        {
            Span<byte> magic = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Read(magic) == 4
                && magic[0] == (byte)'P' && magic[1] == (byte)'K' && magic[2] == 0x03 && magic[3] == 0x04;
        }
        catch { return false; }
    }

    private static void TryDelete(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
