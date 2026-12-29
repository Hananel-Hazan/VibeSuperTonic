using System.Diagnostics;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Daemon-side coordinator for GitHub release checks, verified AppImage
/// self-updates, and automatic post-update store hygiene.
///
/// <para><b>Never on the hotkey critical path.</b> Background checks wait after
/// startup before touching the network, respect <c>ETag</c> / <c>304</c> and
/// <see cref="UpdateOptions.EffectiveIntervalHours"/>, and never interrupt active
/// speech.</para>
/// </summary>
internal sealed class AppUpdateService
{
    private readonly string _dataDir;
    private readonly string _modelsRoot;
    private readonly string _currentVersion;
    private readonly Func<UpdateOptions> _getOptions;
    private readonly Func<bool> _isGpuHealthy;
    private readonly Func<string> _getConfiguredProvider;
    private readonly Func<bool> _isBusy;
    private readonly Action<string> _log;
    private readonly Func<HttpClient> _httpFactory;
    private readonly Func<string, CancellationToken, Task<(bool Ok, string? Version, string? Error)>> _probeVersion;
    private readonly Func<DateTime> _utcNow;
    private readonly Action<string>? _triggerRestart;

    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly object _stateLock = new();
    private UpdateCheckResult? _latestResult;

    public InstallKind Kind { get; }
    public string? AppImageFile { get; }
    public string StatePath => UpdateStateStore.PathIn(_dataDir);

    internal TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(45);
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Raised when the background watcher finds a newer, non-skipped release.</summary>
    public event Action<UpdateCheckResult>? UpdateAvailable;

    public UpdateCheckResult? LatestResult
    {
        get { lock (_stateLock) return _latestResult; }
    }

    public AppUpdateService(
        string dataDir,
        string modelsRoot,
        string currentVersion,
        Func<UpdateOptions> getOptions,
        Func<bool> isGpuHealthy,
        Func<string> getConfiguredProvider,
        Func<bool> isBusy,
        Action<string> log,
        InstallKind? installKindOverride = null,
        string? appImageFileOverride = null,
        Func<HttpClient>? httpClientFactory = null,
        Func<string, CancellationToken, Task<(bool Ok, string? Version, string? Error)>>? probeAppImageVersion = null,
        Func<DateTime>? utcNow = null,
        Action<string>? triggerRestart = null)
    {
        _dataDir = dataDir;
        _modelsRoot = modelsRoot;
        _currentVersion = currentVersion;
        _getOptions = getOptions;
        _isGpuHealthy = isGpuHealthy;
        _getConfiguredProvider = getConfiguredProvider;
        _isBusy = isBusy;
        _log = log;
        Kind = installKindOverride ?? DetectInstallKind();
        AppImageFile = appImageFileOverride ?? (Kind == InstallKind.LinuxAppImage ? LinuxDataPaths.AppImageFile : null);
        _httpFactory = httpClientFactory ?? (() => GitHubReleaseClient.CreateHttpClient(currentVersion));
        _probeVersion = probeAppImageVersion ?? ProbeAppImageVersionAsync;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _triggerRestart = triggerRestart;
    }

    public static InstallKind DetectInstallKind()
    {
        if (LinuxDataPaths.Sandbox is { Kind: LinuxDataPaths.SandboxKind.Snap })
            return InstallKind.LinuxSnap;
        if (LinuxDataPaths.Sandbox is { Kind: LinuxDataPaths.SandboxKind.Flatpak })
            return InstallKind.LinuxFlatpak;
        if (LinuxDataPaths.IsAppImage)
            return InstallKind.LinuxAppImage;
        return InstallKind.LinuxTarball;
    }

    /// <summary>
    /// Run post-update store hygiene automatically after a version change,
    /// completed self-update, or when known dead legacy artifacts are present.
    /// </summary>
    public HygieneReport? RunStartupHygieneIfNeeded(InstallCheck? installCheck)
    {
        var opts = _getOptions();
        if (!opts.AutoCleanupAfterUpdate) return null;

        var state = UpdateStateStore.Load(StatePath);
        bool versionChanged = !string.IsNullOrWhiteSpace(installCheck?.PreviousVersion);
        bool pendingUpdateCleanup = !string.IsNullOrWhiteSpace(state.PendingCleanupFromVersion)
            || !string.IsNullOrWhiteSpace(state.PendingRollbackBackup);
        bool hasLegacyCache = Directory.Exists(Path.Combine(_modelsRoot, StoreHygiene.LegacyOnnxOptimizedDirName));
        bool hasStaleGuard = _isGpuHealthy()
            && !string.Equals(_getConfiguredProvider(), "cpu", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(_dataDir, "gpu-guard.json"));

        if (!versionChanged && !pendingUpdateCleanup && !hasLegacyCache && !hasStaleGuard)
            return null;

        bool cleanRollback = !opts.KeepRollbackBackup && !string.IsNullOrWhiteSpace(state.PendingRollbackBackup);
        var report = StoreHygiene.Run(new StoreHygieneOptions(
            DataDir: _dataDir,
            ModelsRoot: _modelsRoot,
            DryRun: false,
            GpuHealthy: _isGpuHealthy(),
            ConfiguredProvider: _getConfiguredProvider(),
            PendingRollbackBackupPath: state.PendingRollbackBackup,
            CleanRollbackBackup: cleanRollback,
            AppImageFile: AppImageFile,
            UtcNow: _utcNow(),
            CurrentVersion: _currentVersion));

        string? nextBackup = state.PendingRollbackBackup;
        if (cleanRollback || (!string.IsNullOrWhiteSpace(nextBackup) && !File.Exists(nextBackup)))
            nextBackup = null;

        var updated = state with
        {
            PendingCleanupFromVersion = null,
            PendingRollbackBackup = nextBackup,
            LastHygieneUtc = _utcNow().ToString("O"),
            LastHygieneSummary = report.Summary,
        };
        UpdateStateStore.Save(StatePath, updated);

        if (report.Items.Count > 0)
            _log($"hygiene: {report.Summary}");

        return report;
    }

    /// <summary>Run store hygiene on demand (preview with <paramref name="dryRun"/>).</summary>
    public HygieneReport RunHygiene(bool dryRun)
    {
        var opts = _getOptions();
        var state = UpdateStateStore.Load(StatePath);
        bool cleanRollback = !opts.KeepRollbackBackup && !string.IsNullOrWhiteSpace(state.PendingRollbackBackup);

        var report = StoreHygiene.Run(new StoreHygieneOptions(
            DataDir: _dataDir,
            ModelsRoot: _modelsRoot,
            DryRun: dryRun,
            GpuHealthy: _isGpuHealthy(),
            ConfiguredProvider: _getConfiguredProvider(),
            PendingRollbackBackupPath: state.PendingRollbackBackup,
            CleanRollbackBackup: cleanRollback,
            AppImageFile: AppImageFile,
            UtcNow: _utcNow(),
            CurrentVersion: _currentVersion));

        if (!dryRun)
        {
            string? nextBackup = state.PendingRollbackBackup;
            if (cleanRollback || (!string.IsNullOrWhiteSpace(nextBackup) && !File.Exists(nextBackup)))
                nextBackup = null;

            UpdateStateStore.Save(StatePath, state with
            {
                PendingCleanupFromVersion = null,
                PendingRollbackBackup = nextBackup,
                LastHygieneUtc = _utcNow().ToString("O"),
                LastHygieneSummary = report.Summary,
            });
            if (report.Items.Count > 0)
                _log($"hygiene: {report.Summary}");
        }

        return report;
    }

    /// <summary>
    /// Return cached update status if fresh (unless <paramref name="force"/> is true),
    /// otherwise query GitHub Releases with ETag conditional caching.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct)
    {
        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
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
                var cachedEval = GitHubReleaseClient.Evaluate(
                    cached, _currentVersion, Kind, opts.SkippedVersion,
                    RuntimeInformation.ProcessArchitecture, fromCache: true, state.LastCheckedUtc);
                lock (_stateLock) _latestResult = cachedEval;
                return cachedEval;
            }

            using var http = _httpFactory();
            var (result, nextState) = await GitHubReleaseClient.CheckLatestAsync(
                http,
                _currentVersion,
                Kind,
                repo,
                opts.IncludePrereleases,
                opts.SkippedVersion,
                state,
                RuntimeInformation.ProcessArchitecture,
                now,
                ct).ConfigureAwait(false);

            UpdateStateStore.Save(StatePath, nextState);
            if (result.Ok)
                lock (_stateLock) _latestResult = result;

            return result;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    /// Return the last cached check result without making any network call (used by the
    /// UI window on connect so opening the window stays instant and offline-friendly).
    /// </summary>
    public UpdateCheckResult? CachedSnapshot()
    {
        var opts = _getOptions();
        var state = UpdateStateStore.Load(StatePath);
        if (state.CachedRelease is not { } cached) return LatestResult;
        return GitHubReleaseClient.Evaluate(
            cached, _currentVersion, Kind, opts.SkippedVersion,
            RuntimeInformation.ProcessArchitecture, fromCache: true, state.LastCheckedUtc);
    }

    /// <summary>
    /// Download, SHA-256 verify, probe, and atomically apply a newer AppImage release,
    /// keeping a rollback backup and scheduling clean daemon restart.
    /// </summary>
    public async Task<UpdateCheckResult> ApplyAppImageUpdateAsync(
        IProgress<UpdateProgress>? progress,
        bool force,
        CancellationToken ct)
    {
        if (!await _applyGate.WaitAsync(0, ct).ConfigureAwait(false))
            return FailApply("an update is already in progress");

        string? tempPath = null;
        try
        {
            if (Kind != InstallKind.LinuxAppImage || string.IsNullOrWhiteSpace(AppImageFile))
            {
                string why = Kind switch
                {
                    InstallKind.LinuxSnap => "Snap installs update through Snap (`snap refresh vibesupertonic`), not directly from GitHub.",
                    InstallKind.LinuxFlatpak => "Flatpak installs update through Flatpak (`flatpak update`), not directly from GitHub.",
                    InstallKind.LinuxTarball => "Tarball installs are updated by extracting the new release archive from GitHub.",
                    _ => "In-place self-update is only supported for AppImage installs.",
                };
                return FailApply(why);
            }

            if (_isBusy())
                return FailApply("cannot apply an update while speaking or installing a voice — wait until idle and retry");

            string fullAppImage = Path.GetFullPath(AppImageFile);
            string? imageDir = Path.GetDirectoryName(fullAppImage);
            if (string.IsNullOrEmpty(imageDir) || !Directory.Exists(imageDir) || !File.Exists(fullAppImage))
                return FailApply($"AppImage file not found at {fullAppImage}");

            progress?.Report(new UpdateProgress("checking", Message: "Checking GitHub for the latest release..."));
            var check = await CheckAsync(force: true, ct).ConfigureAwait(false);
            if (!check.Ok)
                return check;

            if (!check.UpdateAvailable && !force)
                return check with { StatusMessage = $"Already up to date ({_currentVersion})." };

            if (check.Asset is not { } asset)
                return FailApply($"release {check.LatestVersion} has no matching AppImage asset for this architecture");

            if (string.IsNullOrWhiteSpace(asset.Sha256))
                return FailApply($"refusing unverified update: release {check.LatestVersion} asset '{asset.Name}' has no SHA-256 digest");

            tempPath = Path.Combine(
                imageDir,
                $"{StoreHygiene.UpdateTempPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");

            progress?.Report(new UpdateProgress("downloading", 0, asset.Size, $"Downloading {asset.Name}..."));
            using (var http = _httpFactory())
            {
                var (dlOk, dlErr) = await GitHubReleaseClient.DownloadVerifiedAssetAsync(
                    http, asset, tempPath, progress, ct).ConfigureAwait(false);
                if (!dlOk)
                    return FailApply(dlErr ?? "download failed");
            }

            if (!HasElfHeader(tempPath))
                return FailApply($"downloaded file '{asset.Name}' is not a valid Linux executable");

            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(tempPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            progress?.Report(new UpdateProgress("verifying", asset.Size, asset.Size, "Verifying new AppImage binary..."));
            var (probeOk, probedVersion, probeErr) = await _probeVersion(tempPath, ct).ConfigureAwait(false);
            if (!probeOk)
                return FailApply($"downloaded AppImage failed self-check: {probeErr ?? "could not read version"}");

            if (check.LatestVersion is not null
                && UpdateVersion.TryParse(probedVersion, out var gotVer)
                && UpdateVersion.TryParse(check.LatestVersion, out var wantVer)
                && gotVer!.CompareTo(wantVer!) != 0)
            {
                return FailApply($"downloaded AppImage reported version {probedVersion}, expected {check.LatestVersion}");
            }

            // Create an atomic rollback backup before touching the live AppImage.
            string safeOldVer = SanitizeVersionForFilename(_currentVersion);
            string backupPath = $"{fullAppImage}{StoreHygiene.RollbackBackupMarker}{safeOldVer}";
            string backupTemp = $"{backupPath}.{Environment.ProcessId}.tmp";
            progress?.Report(new UpdateProgress("installing", asset.Size, asset.Size, "Saving rollback copy and replacing AppImage..."));
            try
            {
                File.Copy(fullAppImage, backupTemp, overwrite: true);
                File.Move(backupTemp, backupPath, overwrite: true);
            }
            catch (Exception ex)
            {
                TryDelete(backupTemp);
                return FailApply($"could not create rollback backup before replacing AppImage: {ex.Message}");
            }

            // Record cleanup/rollback state BEFORE the atomic swap so the next boot always cleans up.
            var state = UpdateStateStore.Load(StatePath);
            UpdateStateStore.Save(StatePath, state with
            {
                PendingRollbackBackup = backupPath,
                PendingCleanupFromVersion = _currentVersion,
                LastUpdateAppliedUtc = _utcNow().ToString("O"),
                LastUpdateFromVersion = _currentVersion,
            });

            // Atomic swap on the same filesystem.
            try
            {
                File.Move(tempPath, fullAppImage, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                return FailApply($"could not replace {fullAppImage}: {ex.Message}");
            }

            // Refresh vst-ctl immediately from the new AppImage (best-effort; daemon boot also ensures it).
            await TryEnsureClientAsync(fullAppImage, ct).ConfigureAwait(false);

            _log($"update: replaced {fullAppImage} ({_currentVersion} -> {check.LatestVersion}); restarting daemon");
            progress?.Report(new UpdateProgress("restarting", asset.Size, asset.Size,
                $"Updated to {check.LatestVersion}. Restarting VibeSuperTonic..."));

            _triggerRestart?.Invoke(fullAppImage);

            return check with
            {
                Ok = true,
                StatusMessage = $"Updated from {_currentVersion} to {check.LatestVersion}. Restarting VibeSuperTonic...",
            };
        }
        finally
        {
            if (tempPath is not null) TryDelete(tempPath);
            _applyGate.Release();
        }
    }

    /// <summary>
    /// Background loop that checks GitHub on schedule (never inside Snap/Flatpak,
    /// never when Mode is Off, never on the hotkey critical path).
    /// </summary>
    public async Task WatchLoopAsync(CancellationToken ct)
    {
        if (Kind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak)
            return;

        try
        {
            if (StartupDelay > TimeSpan.Zero)
                await Task.Delay(StartupDelay, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var opts = _getOptions();
                string mode = opts.EffectiveMode;
                if (mode != UpdateModes.Off)
                {
                    var result = await CheckAsync(force: false, ct).ConfigureAwait(false);
                    if (result.Ok && result.UpdateAvailable && !result.Skipped && result.LatestVersion is { } latest)
                    {
                        if (mode == UpdateModes.Auto && result.CanSelfUpdate && !_isBusy())
                        {
                            _log($"update: automatic update mode applying {latest} while idle");
                            var applied = await ApplyAppImageUpdateAsync(progress: null, force: false, ct).ConfigureAwait(false);
                            if (applied.Ok) return; // daemon is restarting into new version
                            _log($"update: automatic apply did not complete ({applied.Error ?? "unknown"}); notifying user instead");
                        }

                        var state = UpdateStateStore.Load(StatePath);
                        if (!string.Equals(state.LastNotifiedVersion, latest, StringComparison.Ordinal))
                        {
                            UpdateStateStore.Save(StatePath, state with { LastNotifiedVersion = latest });
                            _log($"update: version {latest} is available on GitHub (current {_currentVersion})");
                            UpdateAvailable?.Invoke(result);
                        }
                    }
                }

                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex) { _log($"update: background check stopped: {ex.GetType().Name}: {ex.Message}"); }
    }

    private UpdateCheckResult FailApply(string error) => new(
        Ok: false,
        CurrentVersion: _currentVersion,
        InstallKind: Kind,
        ManagedExternally: Kind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak,
        CanSelfUpdate: Kind == InstallKind.LinuxAppImage,
        UpdateAvailable: false,
        Skipped: false,
        FromCache: false,
        Error: error);

    private static bool HasElfHeader(string path)
    {
        try
        {
            Span<byte> magic = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Read(magic) == 4
                && magic[0] == 0x7F && magic[1] == (byte)'E' && magic[2] == (byte)'L' && magic[3] == (byte)'F';
        }
        catch { return false; }
    }

    private static async Task<(bool Ok, string? Version, string? Error)> ProbeAppImageVersionAsync(
        string imagePath, CancellationToken ct)
    {
        var direct = await RunVersionProbeAsync(imagePath, extractAndRun: false, ct).ConfigureAwait(false);
        if (direct.Ok) return direct;

        // Fallback when /dev/fuse is unavailable.
        if (!File.Exists("/dev/fuse"))
            return await RunVersionProbeAsync(imagePath, extractAndRun: true, ct).ConfigureAwait(false);

        return direct;
    }

    private static async Task<(bool Ok, string? Version, string? Error)> RunVersionProbeAsync(
        string imagePath, bool extractAndRun, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(imagePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--version");
            if (extractAndRun)
                psi.Environment["APPIMAGE_EXTRACT_AND_RUN"] = "1";

            using var proc = Process.Start(psi);
            if (proc is null) return (false, null, "could not start AppImage process");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, null, "AppImage --version check timed out");
            }

            string output = (await stdoutTask.ConfigureAwait(false)).Trim();
            string err = (await stderrTask.ConfigureAwait(false)).Trim();
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return (false, null, string.IsNullOrWhiteSpace(err) ? $"exit code {proc.ExitCode}" : err);

            // Take the last non-empty line in case the AppImage runtime prints a portable-home banner.
            string[] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            string versionLine = lines.Length > 0 ? lines[^1].Trim() : output;
            return (true, versionLine, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private static async Task TryEnsureClientAsync(string appImagePath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(appImagePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("daemon");
            psi.ArgumentList.Add("--ensure-client");
            using var proc = Process.Start(psi);
            if (proc is null) return;

            var _out = proc.StandardOutput.ReadToEndAsync(ct);
            var _err = proc.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch { try { proc.Kill(entireProcessTree: true); } catch { } }
        }
        catch { /* daemon startup also ensures vst-ctl */ }
    }

    private static string SanitizeVersionForFilename(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "prev";
        var chars = version.Trim()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')
            .ToArray();
        return chars.Length > 0 ? new string(chars) : "prev";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
