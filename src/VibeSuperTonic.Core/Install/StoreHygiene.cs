using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Core.Install;

/// <summary>One file or cache entry found or removed by <see cref="StoreHygiene"/>.</summary>
public sealed record HygieneItem(
    string Category,
    string Path,
    long Bytes,
    bool Removed,
    string Reason);

/// <summary>Summary of a <see cref="StoreHygiene.Run"/> pass (dry-run or applied).</summary>
public sealed record HygieneReport(
    bool DryRun,
    IReadOnlyList<HygieneItem> Items,
    long TotalBytes,
    string Summary);

/// <summary>Inputs for <see cref="StoreHygiene.Run"/>.</summary>
public sealed record StoreHygieneOptions(
    string DataDir,
    string ModelsRoot,
    bool DryRun = false,
    bool GpuHealthy = false,
    string? ConfiguredProvider = null,
    string? PendingRollbackBackupPath = null,
    bool CleanRollbackBackup = false,
    string? AppImageFile = null,
    int MaxSettingsBackups = 2,
    DateTime? UtcNow = null,
    string? CurrentVersion = null);

/// <summary>
/// Cross-platform, post-update and on-demand file hygiene for a VibeSuperTonic store.
///
/// <para><b>Safety invariants:</b></para>
/// <list type="bullet">
///   <item>Only touches files that VibeSuperTonic itself creates under <c>models/</c>,
///   <c>data/</c>, or updater staging/rollback files beside <c>AppImageFile</c>.</item>
///   <item>Never follows symlinks (<see cref="FileAttributes.ReparsePoint"/>) when deleting.</item>
///   <item>Never deletes active models, active settings, active logs, or fresh <c>*.part</c>
///   download-resume files.</item>
///   <item>Only removes an AppImage rollback backup when its exact path matches a
///   VibeSuperTonic-created <c>.vst-bak-</c> file in the same directory as the AppImage.</item>
/// </list>
/// </summary>
public static class StoreHygiene
{
    public const string LegacyOnnxOptimizedDirName = "onnx-optimized";
    public const string OptCacheDirName = ".optcache";
    public const string UpdateTempPrefix = ".vst-update-";
    public const string RollbackBackupMarker = ".vst-bak-";

    private static readonly TimeSpan TempFileMaxAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan ModelTempMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan AbandonedPartMaxAge = TimeSpan.FromDays(14);
    private static readonly TimeSpan ObsoleteRootLogMaxAge = TimeSpan.FromDays(7);

    private static readonly string[] LegacySupertonicUnkeyedFiles =
    [
        "duration_predictor.onnx",
        "text_encoder.onnx",
        "vector_estimator.onnx",
        "vocoder.onnx",
    ];

    private static readonly string[] ObsoleteRootLogNames =
    [
        "daemon.log",
        "run.log",
        "startup.log",
    ];

    /// <summary>Run all store hygiene passes (or preview them when <see cref="StoreHygieneOptions.DryRun"/> is true).</summary>
    public static HygieneReport Run(StoreHygieneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        DateTime now = options.UtcNow ?? DateTime.UtcNow;
        var items = new List<HygieneItem>();

        if (!string.IsNullOrWhiteSpace(options.ModelsRoot) && Directory.Exists(options.ModelsRoot))
        {
            CleanLegacyOnnxOptimized(options.ModelsRoot, options.DryRun, items);
            CleanOrphanOptCache(options.ModelsRoot, now, options.DryRun, items);
            CleanAbandonedModelTemps(options.ModelsRoot, now, options.DryRun, items);
        }

        if (!string.IsNullOrWhiteSpace(options.DataDir) && Directory.Exists(options.DataDir))
        {
            CleanAbandonedDataTemps(options.DataDir, now, options.DryRun, items);
            CleanObsoleteRootLogs(options.DataDir, now, options.DryRun, items);
            CleanExcessSettingsBackups(options.DataDir, Math.Max(0, options.MaxSettingsBackups), options.DryRun, items);
            CleanStaleGpuGuard(options.DataDir, options.GpuHealthy, options.ConfiguredProvider, options.DryRun, items);
            CleanDownloadedUpdateArchives(options.DataDir, options.CurrentVersion, now, options.DryRun, items);
        }

        if (!string.IsNullOrWhiteSpace(options.AppImageFile))
        {
            CleanAppImageUpdateLeftovers(
                options.AppImageFile,
                options.PendingRollbackBackupPath,
                options.CleanRollbackBackup,
                now,
                options.DryRun,
                items);
        }

        long totalBytes = items.Sum(i => i.Bytes);
        string summary = FormatSummary(items, totalBytes, options.DryRun);
        return new HygieneReport(options.DryRun, items, totalBytes, summary);
    }

    /// <summary>
    /// Remove legacy <c>models/onnx-optimized/</c> Supertonic cache files (called both by
    /// <see cref="Run"/> and when the last Supertonic voice is removed).
    /// </summary>
    public static long PurgeLegacyOnnxOptimized(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot) || !Directory.Exists(modelsRoot))
            return 0;

        var items = new List<HygieneItem>();
        CleanLegacyOnnxOptimized(modelsRoot, dryRun: false, items);
        return items.Where(i => i.Removed).Sum(i => i.Bytes);
    }

    private static void CleanLegacyOnnxOptimized(string modelsRoot, bool dryRun, List<HygieneItem> items)
    {
        string? legacyDir = StorePath.Under(modelsRoot, LegacyOnnxOptimizedDirName);
        if (legacyDir is null || !Directory.Exists(legacyDir) || IsReparsePoint(legacyDir))
            return;

        try
        {
            foreach (string file in Directory.EnumerateFiles(legacyDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                bool isLegacyGraph =
                    name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                    && (name.Contains(".optimized-", StringComparison.OrdinalIgnoreCase)
                        || LegacySupertonicUnkeyedFiles.Contains(name, StringComparer.OrdinalIgnoreCase));
                bool isLegacyTmp = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

                if (!isLegacyGraph && !isLegacyTmp) continue;

                TryCleanFile(file, "legacy-optcache",
                    "superseded legacy Supertonic cache (replaced by models/.optcache)",
                    dryRun, items);
            }

            if (!dryRun)
                TryDeleteEmptyDir(legacyDir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanOrphanOptCache(string modelsRoot, DateTime now, bool dryRun, List<HygieneItem> items)
    {
        string? cacheDir = StorePath.Under(modelsRoot, OptCacheDirName);
        if (cacheDir is null || !Directory.Exists(cacheDir) || IsReparsePoint(cacheDir))
            return;

        // Compute installed engines lazily once for this pass.
        bool hasSupertonic = SupertonicVoiceInstaller.IsModelInstalled(modelsRoot)
            || SupertonicVoiceStore.InstalledStyles(modelsRoot).Count > 0;
        bool hasKokoro = HasAnyVoicesIn(KokoroAssets.VoicesDirectoryFor(modelsRoot), ["*.bin"])
            || File.Exists(Path.Combine(modelsRoot, KokoroAssets.StoreFolderName, "voices.bin"));
        bool hasPhonon = HasAnyVoicesIn(PhononAssets.VoicesDirectoryFor(modelsRoot), ["*.bin", "*.json"]);
        bool hasBlueTts = HasAnyVoicesIn(BlueTtsAssets.VoicesDirectoryFor(modelsRoot), ["*.json", "*.bin"]);
        bool hasBlueTtsHebrew = BlueTtsAssets.HasHebrewPack(modelsRoot);
        bool hasBlueTtsCloner = BlueTtsAssets.HasReferenceEncoder(modelsRoot);
        var piperInstaller = new PiperVoiceInstaller(modelsRoot);
        var installedPiper = new HashSet<string>(piperInstaller.Installed(), StringComparer.OrdinalIgnoreCase);
        bool hasPhonikudVoice = piperInstaller.HasAnyInstalledPhonikudVoice();

        try
        {
            foreach (string file in Directory.EnumerateFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsOlderThan(file, now, TempFileMaxAge))
                    {
                        TryCleanFile(file, "orphan-optcache",
                            "abandoned cache build temporary file", dryRun, items);
                    }
                    continue;
                }

                if (!name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                    || !name.Contains(".optimized-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int sep = name.IndexOf("__", StringComparison.Ordinal);
                if (sep <= 0) continue; // un-owned/legacy name without owner tag: leave for LRU cap

                string owner = name[..sep];
                string? orphanReason = CheckOrphanOwner(
                    owner,
                    hasSupertonic,
                    hasKokoro,
                    hasPhonon,
                    hasBlueTts,
                    hasBlueTtsHebrew,
                    hasBlueTtsCloner,
                    installedPiper,
                    hasPhonikudVoice);
                if (orphanReason is not null)
                    TryCleanFile(file, "orphan-optcache", orphanReason, dryRun, items);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string? CheckOrphanOwner(
        string ownerTag,
        bool hasSupertonic,
        bool hasKokoro,
        bool hasPhonon,
        bool hasBlueTts,
        bool hasBlueTtsHebrew,
        bool hasBlueTtsCloner,
        IReadOnlySet<string> installedPiperVoices,
        bool hasPhonikudVoice)
    {
        if (string.Equals(ownerTag, "supertonic", StringComparison.OrdinalIgnoreCase))
            return hasSupertonic ? null : "cached graph for removed Supertonic engine";

        if (string.Equals(ownerTag, "kokoro", StringComparison.OrdinalIgnoreCase)
            || ownerTag.StartsWith("kokoro-", StringComparison.OrdinalIgnoreCase))
            return hasKokoro ? null : "cached graph for removed Kokoro engine";

        if (string.Equals(ownerTag, "phonon", StringComparison.OrdinalIgnoreCase)
            || ownerTag.StartsWith("phonon-", StringComparison.OrdinalIgnoreCase))
            return hasPhonon ? null : "cached graph for removed Phonon engine";

        if (string.Equals(ownerTag, "bluetts-renikud", StringComparison.OrdinalIgnoreCase))
            return hasBlueTts && hasBlueTtsHebrew ? null : "cached graph for removed BlueTTS Hebrew (RenikudPlus) pack";

        if (string.Equals(ownerTag, "bluetts-cloner", StringComparison.OrdinalIgnoreCase))
            return hasBlueTts && hasBlueTtsCloner ? null : "cached graph for removed BlueTTS voice cloner pack";

        if (string.Equals(ownerTag, "bluetts", StringComparison.OrdinalIgnoreCase)
            || ownerTag.StartsWith("bluetts-", StringComparison.OrdinalIgnoreCase))
            return hasBlueTts ? null : "cached graph for removed BlueTTS engine";

        if (string.Equals(ownerTag, PhonikudAssets.DependencyId, StringComparison.OrdinalIgnoreCase))
            return hasPhonikudVoice ? null : "cached graph for unused Phonikud Hebrew helper";

        if (ownerTag.StartsWith("piper-", StringComparison.OrdinalIgnoreCase))
        {
            string voiceId = ownerTag["piper-".Length..];
            if (voiceId.Length > 0 && !installedPiperVoices.Contains(voiceId))
                return $"cached graph for removed Piper voice '{voiceId}'";
            return null;
        }

        // Unknown/future owner tag: never delete blindly.
        return null;
    }

    private static void CleanAbandonedModelTemps(string modelsRoot, DateTime now, bool dryRun, List<HygieneItem> items)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(modelsRoot, "*", SearchOption.AllDirectories))
            {
                if (IsInsideOptCache(modelsRoot, file)) continue;

                string name = Path.GetFileName(file);
                if (name.StartsWith(".vst-write-probe-", StringComparison.Ordinal)
                    && IsOlderThan(file, now, TempFileMaxAge))
                {
                    TryCleanFile(file, "abandoned-temp", "leftover write probe file", dryRun, items);
                }
                else if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                         && IsOlderThan(file, now, ModelTempMaxAge))
                {
                    TryCleanFile(file, "abandoned-temp", "abandoned model temporary file", dryRun, items);
                }
                else if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                         && IsOlderThan(file, now, AbandonedPartMaxAge))
                {
                    TryCleanFile(file, "abandoned-temp", "abandoned partial download older than 14 days", dryRun, items);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanAbandonedDataTemps(string dataDir, DateTime now, bool dryRun, List<HygieneItem> items)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dataDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                bool isProbe = name.StartsWith(".write-probe-", StringComparison.Ordinal)
                    || name.StartsWith(".vst-write-probe-", StringComparison.Ordinal);
                bool isAtomicTmp = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || (name.StartsWith(".settings-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
                    || (name.StartsWith(".gpu-guard-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal));

                if ((isProbe || isAtomicTmp) && IsOlderThan(file, now, TempFileMaxAge))
                {
                    TryCleanFile(file, "abandoned-temp", "abandoned temporary file in data folder", dryRun, items);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanObsoleteRootLogs(string dataDir, DateTime now, bool dryRun, List<HygieneItem> items)
    {
        string activeLog = Path.Combine(dataDir, "logs", "daemon.log");
        if (!File.Exists(activeLog)) return;

        foreach (string logName in ObsoleteRootLogNames)
        {
            string candidate = Path.Combine(dataDir, logName);
            if (!File.Exists(candidate)) continue;
            if (!IsOlderThan(candidate, now, ObsoleteRootLogMaxAge)) continue;

            TryCleanFile(candidate, "obsolete-root-logs",
                "old root log file superseded by data/logs/daemon.log", dryRun, items);
        }
    }

    private static void CleanExcessSettingsBackups(string dataDir, int keepNewest, bool dryRun, List<HygieneItem> items)
    {
        try
        {
            var backups = Directory.EnumerateFiles(dataDir, "settings.json.bak-*", SearchOption.TopDirectoryOnly)
                .Select(p =>
                {
                    try
                    {
                        var fi = new FileInfo(p);
                        return (Path: p, LastWriteUtc: fi.LastWriteTimeUtc, Exists: fi.Exists);
                    }
                    catch { return (Path: p, LastWriteUtc: DateTime.MinValue, Exists: false); }
                })
                .Where(x => x.Exists)
                .OrderByDescending(x => x.LastWriteUtc)
                .ThenByDescending(x => x.Path, StringComparer.Ordinal)
                .ToList();

            if (backups.Count <= keepNewest) return;

            foreach (var old in backups.Skip(keepNewest))
            {
                TryCleanFile(old.Path, "excess-backups",
                    $"older settings backup (keeping newest {keepNewest})", dryRun, items);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanStaleGpuGuard(
        string dataDir,
        bool gpuHealthy,
        string? configuredProvider,
        bool dryRun,
        List<HygieneItem> items)
    {
        if (!gpuHealthy) return;
        if (string.Equals(configuredProvider, "cpu", StringComparison.OrdinalIgnoreCase)) return;

        string marker = Path.Combine(dataDir, "gpu-guard.json");
        if (!File.Exists(marker)) return;

        TryCleanFile(marker, "stale-gpu-guard",
            "stale GPU fault marker (GPU is healthy and active)", dryRun, items);
    }

    private static void CleanDownloadedUpdateArchives(
        string dataDir,
        string? currentVersion,
        DateTime now,
        bool dryRun,
        List<HygieneItem> items)
    {
        string? updatesDir = StorePath.Under(dataDir, "updates");
        if (updatesDir is null || !Directory.Exists(updatesDir) || IsReparsePoint(updatesDir))
            return;

        UpdateVersion.TryParse(currentVersion, out var runningVer);

        try
        {
            foreach (string file in Directory.EnumerateFiles(updatesDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && IsOlderThan(file, now, TempFileMaxAge))
                {
                    TryCleanFile(file, "abandoned-update-temp", "interrupted update download", dryRun, items);
                    continue;
                }

                if (runningVer is null) continue;
                if (!TryExtractArchiveVersion(name, out var archiveVer) || archiveVer is null) continue;

                // Only delete downloaded release archives whose version is already installed (or older).
                if (archiveVer.CompareTo(runningVer) <= 0)
                {
                    TryCleanFile(file, "superseded-update-archive",
                        $"downloaded update archive for v{archiveVer.Normalized} (already running v{runningVer.Normalized})",
                        dryRun, items);
                }
            }

            if (!dryRun)
                TryDeleteEmptyDir(updatesDir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool TryExtractArchiveVersion(string fileName, out UpdateVersion? version)
    {
        version = null;
        const string prefix = "VibeSuperTonic-";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        string rest = fileName[prefix.Length..];
        string? verStr = null;
        foreach (string suffix in new[] { "-win.zip", "-linux-x64.tar.gz", "-linux-arm64.tar.gz" })
        {
            if (rest.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                verStr = rest[..^suffix.Length];
                break;
            }
        }

        return verStr is not null && UpdateVersion.TryParse(verStr, out version);
    }

    private static void CleanAppImageUpdateLeftovers(
        string appImageFile,
        string? pendingRollbackBackupPath,
        bool cleanRollbackBackup,
        DateTime now,
        bool dryRun,
        List<HygieneItem> items)
    {
        try
        {
            string fullImage = Path.GetFullPath(appImageFile);
            string? dir = Path.GetDirectoryName(fullImage);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

            // Clean abandoned temp downloads from interrupted self-updates.
            foreach (string tmp in Directory.EnumerateFiles(dir, UpdateTempPrefix + "*.tmp", SearchOption.TopDirectoryOnly))
            {
                if (IsOlderThan(tmp, now, TempFileMaxAge))
                    TryCleanFile(tmp, "abandoned-update-temp", "interrupted update download", dryRun, items);
            }

            // Only clean the exact rollback backup created by our own updater, and
            // only if it sits inside the AppImage's directory and carries our marker.
            if (cleanRollbackBackup && !string.IsNullOrWhiteSpace(pendingRollbackBackupPath))
            {
                string fullBackup = Path.GetFullPath(pendingRollbackBackupPath);
                string? backupDir = Path.GetDirectoryName(fullBackup);
                string backupName = Path.GetFileName(fullBackup);

                bool sameDir = !string.IsNullOrEmpty(backupDir)
                    && string.Equals(backupDir, dir, StorePath.PathComparison);
                bool hasMarker = backupName.Contains(RollbackBackupMarker, StringComparison.Ordinal);
                bool notCurrentImage = !string.Equals(fullBackup, fullImage, StorePath.PathComparison);

                if (sameDir && hasMarker && notCurrentImage && File.Exists(fullBackup))
                {
                    TryCleanFile(fullBackup, "update-rollback-backup",
                        "previous AppImage rollback backup after verified update", dryRun, items);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool HasAnyVoicesIn(string voicesDir, string[] patterns)
    {
        try
        {
            if (!Directory.Exists(voicesDir)) return false;
            foreach (string pattern in patterns)
            {
                if (Directory.EnumerateFiles(voicesDir, pattern, SearchOption.TopDirectoryOnly).Any())
                    return true;
            }
            return false;
        }
        catch { return true; } // conservative on I/O errors: never treat as empty
    }

    private static bool IsInsideOptCache(string modelsRoot, string filePath)
    {
        string prefix = Path.GetFullPath(Path.Combine(modelsRoot, OptCacheDirName))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(filePath).StartsWith(prefix, StorePath.PathComparison);
    }

    private static bool IsOlderThan(string path, DateTime nowUtc, TimeSpan age)
    {
        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(path);
            return nowUtc - lastWrite >= age;
        }
        catch { return false; }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static void TryCleanFile(string path, string category, string reason, bool dryRun, List<HygieneItem> items)
    {
        try
        {
            if (IsReparsePoint(path)) return;
            var fi = new FileInfo(path);
            if (!fi.Exists) return;

            long len = fi.Length;
            bool removed = false;
            if (!dryRun)
            {
                File.Delete(path);
                removed = true;
            }

            items.Add(new HygieneItem(category, path, len, removed, reason));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteEmptyDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !IsReparsePoint(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{Math.Max(1, bytes / 1024)} KB";
        return $"{bytes} B";
    }

    private static string FormatSummary(IReadOnlyList<HygieneItem> items, long totalBytes, bool dryRun)
    {
        if (items.Count == 0)
            return "store is already clean — nothing to remove";

        string verb = dryRun ? "would remove" : "removed";
        string noun = items.Count == 1 ? "file" : "files";
        return $"{verb} {items.Count} {noun} ({FormatBytes(totalBytes)})";
    }
}
