namespace VibeSuperTonic.Core.Models;

/// <summary>
/// Shared download, SHA-256 verification, directory-safety, pruning, scanning,
/// and removal primitives for all engine voice installers under <c>models/</c>.
/// </summary>
public abstract class VoiceInstallerBase
{
    protected readonly string _modelsRoot;
    protected readonly Func<Manifest, ModelDownloader> _downloaders;

    protected VoiceInstallerBase(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _downloaders = downloaders ?? (m => new ModelDownloader(modelsRoot, m, maxConcurrency: 1));
    }

    public string ModelsRoot => _modelsRoot;

    protected bool PrepareManifestDirectories(
        Manifest manifest,
        string voiceId,
        string storeLabel,
        out string? error)
    {
        try
        {
            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } targetPath)
                {
                    error = $"the catalog entry '{voiceId}' names a path escaping the models directory. Nothing was downloaded.";
                    return false;
                }

                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
            }

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"cannot prepare {storeLabel} directory: {ex.Message}";
            return false;
        }
    }

    protected async Task<bool> RunDownloadWithPruneAsync(
        Manifest manifest,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct,
        Func<Task> pruneAsync)
    {
        bool ok;
        try
        {
            ok = await _downloaders(manifest).EnsureAllAsync(log, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            await pruneAsync();
            throw;
        }

        if (!ok)
        {
            await pruneAsync();
            return false;
        }

        return true;
    }

    protected bool AreAllManifestFilesPresent(Manifest manifest)
    {
        foreach (var entry in manifest.Files)
        {
            if (StorePath.Under(_modelsRoot, entry.Path) is not { } full || !File.Exists(full))
                return false;
        }
        return true;
    }

    protected async Task<(bool AllSharedVerified, bool VoiceVerified)> VerifyAndDeleteCorruptUnderStoreAsync(
        Manifest manifest,
        string storePrefix,
        string fullVoicePath,
        CancellationToken ct)
    {
        bool allSharedVerified = true;
        bool voiceVerified = false;
        string normalizedVoicePath = Path.GetFullPath(fullVoicePath);

        foreach (var entry in manifest.Files)
        {
            if (StorePath.Under(_modelsRoot, entry.Path) is not { } full)
                continue;
            if (!full.StartsWith(storePrefix, StorePath.PathComparison))
                continue;

            bool isVoiceFile = string.Equals(
                Path.GetFullPath(full),
                normalizedVoicePath,
                StorePath.PathComparison);

            if (!File.Exists(full))
            {
                if (!isVoiceFile) allSharedVerified = false;
                continue;
            }

            if (await ModelDownloader.VerifyAsync(full, entry, ct))
            {
                if (isVoiceFile) voiceVerified = true;
                continue;
            }

            if (!isVoiceFile) allSharedVerified = false;
            try { File.Delete(full); } catch { }
        }

        return (allSharedVerified, voiceVerified);
    }

    protected void DeleteManifestFilesUnderPrefix(Manifest manifest, string prefix)
    {
        foreach (var entry in manifest.Files)
        {
            if (StorePath.Under(_modelsRoot, entry.Path) is not { } full)
                continue;
            if (!full.StartsWith(prefix, StorePath.PathComparison))
                continue;
            if (File.Exists(full))
            {
                try { File.Delete(full); } catch { }
            }
        }
    }

    protected static IReadOnlyList<string> ScanVoiceIds(string voicesDir, string searchPattern)
    {
        try
        {
            if (!Directory.Exists(voicesDir))
                return Array.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            foreach (string file in Directory.EnumerateFiles(voicesDir, searchPattern, SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(id)
                    && StorePath.IsSafeVoiceId(id)
                    && id.Length == id.Trim().Length
                    && seen.Add(id))
                {
                    ids.Add(id);
                }
            }

            ids.Sort(StringComparer.Ordinal);
            return ids;
        }
        catch { return Array.Empty<string>(); }
    }

    protected static bool HasAnyVoiceFiles(string voicesDir, string searchPattern)
    {
        try
        {
            if (!Directory.Exists(voicesDir)) return false;
            foreach (string file in Directory.EnumerateFiles(voicesDir, searchPattern, SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(id)
                    && StorePath.IsSafeVoiceId(id)
                    && id.Length == id.Trim().Length)
                {
                    return true;
                }
            }
            return false;
        }
        catch { return true; }
    }

    protected static long TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            long len = new FileInfo(path).Length;
            File.Delete(path);
            return len;
        }
        catch { return 0; }
    }

    protected static long TryDeleteDirectoryIfUnder(string dir, string storeRoot)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            string storePrefix = Path.GetFullPath(storeRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(dir);
            if (!full.StartsWith(storePrefix, StorePath.PathComparison)
                && !string.Equals(full, Path.GetFullPath(storeRoot), StorePath.PathComparison))
            {
                return 0;
            }

            long len = new DirectoryInfo(full)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
            Directory.Delete(full, recursive: true);
            return len;
        }
        catch { return 0; }
    }

    protected static void TryDeleteEmptyDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    protected static string FormatFreedBytes(long freed) =>
        freed >= 1024 * 1024
            ? $"{freed / (1024 * 1024)} MB"
            : $"{Math.Max(1, freed / 1024)} KB";
}
