using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Models;

/// <summary>One downloadable Supertonic style entry extracted from <c>models-manifest.json</c>.</summary>
public sealed record SupertonicCatalogVoice(string Id, string Name, ManifestEntry File)
{
    public VoiceId Qualified() => VoiceId.ForSupertonic(Id);
    public long Bytes => File.Bytes;
}

/// <summary>
/// On-demand per-voice installer and remover for Supertonic 3 styles under
/// <c>models/onnx/</c> and <c>models/voice_styles/</c>.
///
/// <para>Follows the same hardened security &amp; atomicity discipline as
/// <see cref="KokoroVoiceInstaller"/>, <see cref="PhononVoiceInstaller"/>, and
/// <see cref="BlueTtsVoiceInstaller"/>:</para>
/// <list type="bullet">
///   <item>Every style id and manifest path is gated by <see cref="StorePath.IsSafeVoiceId"/>,
///   <see cref="StorePath.IsSafeFileName"/>, and <see cref="StorePath.Under"/> before any
///   filesystem operation.</item>
///   <item>Downloads run sequentially (<c>maxConcurrency: 1</c>) through Core's
///   <see cref="ModelDownloader"/> (shared <c>models/onnx/*</c> weights first, then
///   <c>models/voice_styles/&lt;id&gt;.json</c>) with SHA-256 verification before atomic rename.</item>
///   <item>Failed or cancelled installs prune corrupt/unverified artifacts and never strand
///   ~398 MB of orphan ONNX weights on a clean store, while preserving <c>*.part</c> files
///   for Range resume.</item>
///   <item>Removing a style deletes only its <c>voice_styles/&lt;id&gt;.json</c>; removing the
///   last Supertonic style also reclaims the shared <c>models/onnx/</c> directory.</item>
/// </list>
/// </summary>
public sealed class SupertonicVoiceInstaller
{
    public const string OnnxFolderName = "onnx";
    public const string StylesFolderName = SupertonicVoiceStore.StylesFolderName;
    public const string ManifestFileName = "models-manifest.json";
    public const string LicenceName = "OpenRAIL-M";
    public const string LicenceClass = "openrail-m";
    public const string LicenceUrl = "https://huggingface.co/Supertone/supertonic-3";

    public static readonly IReadOnlyList<string> RequiredOnnxFiles =
    [
        "tts.json",
        "unicode_indexer.json",
        "text_encoder.onnx",
        "duration_predictor.onnx",
        "vector_estimator.onnx",
        "vocoder.onnx",
    ];

    private readonly string _modelsRoot;
    private readonly Func<Manifest, ModelDownloader> _downloaders;

    public SupertonicVoiceInstaller(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        // Concurrency 1 preserves onnx/* -> voice_styles/<id>.json order so a style file
        // is never exposed before its shared ONNX weights are verified on disk.
        _downloaders = downloaders ?? (m => new ModelDownloader(modelsRoot, m, maxConcurrency: 1));
    }

    public string OnnxRoot => Path.Combine(_modelsRoot, OnnxFolderName);
    public string StylesRoot => Path.Combine(_modelsRoot, StylesFolderName);

    /// <summary>
    /// Full disk path for <paramref name="styleId"/> (<c>models/voice_styles/&lt;id&gt;.json</c>).
    /// Throws <see cref="ArgumentException"/> on unsafe style IDs.
    /// </summary>
    public string StyleFilePath(string styleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        if (!StorePath.IsSafeVoiceId(styleId))
            throw new ArgumentException(
                $"'{styleId}' is not a safe Supertonic voice id — contains path separators or relative-path tokens.",
                nameof(styleId));

        string? path = StorePath.Under(StylesRoot, styleId.Trim() + ".json");
        if (path is null)
            throw new ArgumentException(
                $"Voice path for '{styleId}' escapes the Supertonic store root.",
                nameof(styleId));
        return path;
    }

    /// <summary>True when all 6 required shared Supertonic files exist under <c>models/onnx/</c>.</summary>
    public bool IsModelInstalled() => IsModelInstalled(_modelsRoot);

    /// <summary>True when all 6 required shared Supertonic files exist under <paramref name="modelsRoot"/>/onnx.</summary>
    public static bool IsModelInstalled(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return false;
        try
        {
            string onnxDir = Path.Combine(modelsRoot, OnnxFolderName);
            if (!Directory.Exists(onnxDir)) return false;
            foreach (string file in RequiredOnnxFiles)
            {
                if (!File.Exists(Path.Combine(onnxDir, file)))
                    return false;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>True when any file exists directly under <c>models/onnx/</c> (complete or partial install).</summary>
    public bool HasAnyOnnxFile()
    {
        try
        {
            return Directory.Exists(OnnxRoot)
                   && Directory.EnumerateFiles(OnnxRoot, "*", SearchOption.TopDirectoryOnly).Any();
        }
        catch { return false; }
    }

    /// <summary>True when <paramref name="styleId"/> has both the shared ONNX pack and its style JSON on disk.</summary>
    public bool IsInstalled(string styleId) =>
        IsModelInstalled() && TryResolveStyleFile(styleId, out _, out _);

    /// <summary>True when a safe style JSON for <paramref name="styleId"/> exists on disk (even if shared ONNX files are incomplete).</summary>
    public bool HasStyleFile(string styleId) =>
        TryResolveStyleFile(styleId, out _, out _);

    /// <summary>
    /// Resolve <paramref name="styleId"/> to an existing file under <see cref="StylesRoot"/>,
    /// matching exact filename first and then case-insensitive stem so CLI invocations like
    /// <c>supertonic:f2</c> locate <c>F2.json</c> on case-sensitive Linux filesystems.
    /// </summary>
    public bool TryResolveStyleFile(string styleId, out string? canonicalId, out string? fullPath)
    {
        canonicalId = null;
        fullPath = null;
        if (string.IsNullOrWhiteSpace(styleId) || !StorePath.IsSafeVoiceId(styleId))
            return false;

        string trimmed = styleId.Trim();
        try
        {
            if (!Directory.Exists(StylesRoot)) return false;

            string? exact = StorePath.Under(StylesRoot, trimmed + ".json");
            if (exact is not null && File.Exists(exact))
            {
                canonicalId = trimmed;
                fullPath = exact;
                return true;
            }

            foreach (string file in Directory.EnumerateFiles(StylesRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrEmpty(stem)
                    || !StorePath.IsSafeVoiceId(stem)
                    || stem.Length != stem.Trim().Length)
                    continue;
                if (!string.Equals(stem, trimmed, StringComparison.OrdinalIgnoreCase))
                    continue;

                string? safe = StorePath.Under(StylesRoot, stem + ".json");
                if (safe is not null && File.Exists(safe))
                {
                    canonicalId = stem;
                    fullPath = safe;
                    return true;
                }
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>Ordered installed Supertonic style IDs (empty when shared ONNX weights are incomplete).</summary>
    public IReadOnlyList<string> Installed()
    {
        try
        {
            if (!IsModelInstalled() || !Directory.Exists(StylesRoot))
                return Array.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            foreach (string file in Directory.EnumerateFiles(StylesRoot, "*.json", SearchOption.TopDirectoryOnly))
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

    /// <summary>Bytes occupied on disk by <paramref name="styleId"/>'s style JSON (0 if absent or unsafe).</summary>
    public long BytesOnDisk(string styleId)
    {
        try
        {
            return TryResolveStyleFile(styleId, out _, out string? path) && path is not null
                ? new FileInfo(path).Length
                : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Extract validated Supertonic style entries from <paramref name="manifest"/>, ordered by ID.
    /// Entries with unsafe paths, traversal tokens, or non-HTTP(S) URLs are silently discarded.
    /// </summary>
    public static IReadOnlyList<SupertonicCatalogVoice> CatalogVoices(Manifest? manifest)
    {
        if (manifest?.Files is null) return Array.Empty<SupertonicCatalogVoice>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var voices = new List<SupertonicCatalogVoice>();

        foreach (var entry in manifest.Files)
        {
            if (!TryParseEntry(entry, out string folder, out string fileName, out var sanitized))
                continue;
            if (!string.Equals(folder, StylesFolderName, StringComparison.Ordinal))
                continue;
            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            string styleId = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrEmpty(styleId)
                || !StorePath.IsSafeVoiceId(styleId)
                || styleId.Length != styleId.Trim().Length
                || !seen.Add(styleId))
            {
                continue;
            }

            voices.Add(new SupertonicCatalogVoice(styleId, DisplayNameFor(styleId), sanitized!));
        }

        voices.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return voices;
    }

    /// <summary>Look up one Supertonic style in <paramref name="manifest"/> (case-insensitive).</summary>
    public static SupertonicCatalogVoice? FindVoice(Manifest? manifest, string? styleId)
    {
        if (manifest is null || string.IsNullOrWhiteSpace(styleId)) return null;
        string trimmed = styleId.Trim();
        foreach (var v in CatalogVoices(manifest))
        {
            if (string.Equals(v.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                return v;
        }
        return null;
    }

    /// <summary>Extract validated shared <c>onnx/*</c> entries from <paramref name="manifest"/>.</summary>
    public static IReadOnlyList<ManifestEntry> SharedOnnxEntries(Manifest? manifest)
    {
        if (manifest?.Files is null) return Array.Empty<ManifestEntry>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shared = new List<ManifestEntry>();
        foreach (var entry in manifest.Files)
        {
            if (!TryParseEntry(entry, out string folder, out string fileName, out var sanitized))
                continue;
            if (!string.Equals(folder, OnnxFolderName, StringComparison.Ordinal))
                continue;
            if (!seen.Add(fileName))
                continue;
            shared.Add(sanitized!);
        }
        return shared;
    }

    /// <summary>
    /// Build a self-contained download manifest (paths relative to <c>modelsRoot</c>) for one
    /// Supertonic style plus the shared <c>onnx/*</c> model files.
    /// </summary>
    public static Manifest ManifestFor(Manifest sourceManifest, SupertonicCatalogVoice voice)
    {
        ArgumentNullException.ThrowIfNull(sourceManifest);
        ArgumentNullException.ThrowIfNull(voice);

        if (!StorePath.IsSafeVoiceId(voice.Id))
            throw new ArgumentException($"'{voice.Id}' is not a safe Supertonic voice id.", nameof(voice));

        var shared = SharedOnnxEntries(sourceManifest);
        var presentNames = new HashSet<string>(
            shared.Select(e => Path.GetFileName(e.Path)),
            StringComparer.OrdinalIgnoreCase);
        var missing = RequiredOnnxFiles.Where(f => !presentNames.Contains(f)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Supertonic manifest is missing required ONNX model file(s): {string.Join(", ", missing)}.");

        var files = new List<ManifestEntry>(shared.Count + 1);
        files.AddRange(shared);
        files.Add(voice.File);

        return new Manifest
        {
            Version = sourceManifest.Version,
            Files = files,
        };
    }

    /// <summary>
    /// Estimated download size in bytes for <paramref name="voice"/>: includes missing shared
    /// <c>models/onnx/*</c> files (~398 MB when Supertonic is not yet installed, ~285 KB when
    /// the shared pack is already on disk).
    /// </summary>
    public long EstimatedDownloadBytes(Manifest sourceManifest, SupertonicCatalogVoice voice)
    {
        ArgumentNullException.ThrowIfNull(sourceManifest);
        ArgumentNullException.ThrowIfNull(voice);

        long total = 0;
        foreach (var entry in SharedOnnxEntries(sourceManifest))
        {
            if (StorePath.Under(_modelsRoot, entry.Path) is { } full && !File.Exists(full))
                total += Math.Max(0, entry.Bytes);
        }

        if (StorePath.Under(_modelsRoot, voice.File.Path) is { } styleFull && !File.Exists(styleFull))
            total += Math.Max(0, voice.File.Bytes);

        return total > 0 ? total : Math.Max(0, voice.File.Bytes);
    }

    /// <summary>Download and SHA-256 verify one Supertonic style (plus shared ONNX pack if missing).</summary>
    public async Task<VoiceInstallResult> InstallAsync(
        SupertonicCatalogVoice voice,
        Manifest sourceManifest,
        IProgress<string>? log = null,
        IProgress<DownloadProgress>? bytes = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(sourceManifest);

        if (!StorePath.IsSafeVoiceId(voice.Id))
            return new VoiceInstallResult(false, voice.Id ?? "",
                $"the Supertonic entry '{voice.Id}' is not a safe voice id. Nothing was downloaded.");

        Manifest manifest;
        try
        {
            manifest = ManifestFor(sourceManifest, voice);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare Supertonic manifest for '{voice.Id}': {ex.Message}");
        }

        string voicePath;
        try
        {
            voicePath = StyleFilePath(voice.Id);
            Directory.CreateDirectory(OnnxRoot);
            Directory.CreateDirectory(StylesRoot);

            foreach (var entry in manifest.Files)
            {
                if (!IsUnderSupertonicDirs(entry.Path, out string? targetPath))
                    return new VoiceInstallResult(false, voice.Id,
                        $"the Supertonic manifest entry '{entry.Path}' escapes the Supertonic store. Nothing was downloaded.");

                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
            }
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare Supertonic store directory: {ex.Message}");
        }

        bool voiceExistedBefore = File.Exists(voicePath);
        bool modelExistedBefore = IsModelInstalled();

        bool ok;
        try
        {
            ok = await _downloaders(manifest).EnsureAllAsync(log, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            await PruneAsync(voicePath, manifest, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            throw;
        }

        if (!ok)
        {
            await PruneAsync(voicePath, manifest, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} did not install — no source produced a verified file", StylesRoot);
        }

        if (!IsInstalled(voice.Id))
        {
            await PruneAsync(voicePath, manifest, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} downloaded but required Supertonic files are missing under {_modelsRoot}", _modelsRoot);
        }

        return new VoiceInstallResult(true, voice.Id,
            $"{voice.Id} installed (44 kHz) — {LicenceName}", voicePath);
    }

    /// <summary>
    /// Remove one Supertonic style JSON. When no Supertonic styles remain installed, also
    /// reclaims the shared <c>models/onnx/</c> weights (~398 MB).
    /// </summary>
    public VoiceInstallResult Remove(string styleId)
    {
        if (string.IsNullOrWhiteSpace(styleId))
            return new VoiceInstallResult(false, styleId ?? "", "no Supertonic voice named");

        if (!StorePath.IsSafeVoiceId(styleId))
            return new VoiceInstallResult(false, styleId.Trim(),
                $"'{styleId.Trim()}' is not a safe Supertonic voice id — contains path separators or relative-path tokens. Nothing was removed.");

        string id = styleId.Trim();
        if (!TryResolveStyleFile(id, out string? canonicalId, out string? stylePath)
            || canonicalId is null || stylePath is null)
        {
            return new VoiceInstallResult(false, id, $"{id} is not installed");
        }

        long freed = 0;
        try
        {
            freed = new FileInfo(stylePath).Length;
            File.Delete(stylePath);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, canonicalId, $"could not remove {canonicalId}: {ex.Message}", stylePath);
        }

        if (!HasAnyStyleFilesRemaining())
        {
            freed += TryDeleteOnnxDir();
            TryDeleteEmptyDir(StylesRoot);
        }

        string freedLabel = freed >= 1024 * 1024
            ? $"{freed / (1024 * 1024)} MB"
            : $"{Math.Max(1, freed / 1024)} KB";
        return new VoiceInstallResult(true, canonicalId, $"{canonicalId} removed — {freedLabel} freed", stylePath);
    }

    public static string DisplayNameFor(string styleId)
    {
        if (styleId.Length >= 2 && styleId[1..].All(char.IsAsciiDigit))
        {
            if (styleId[0] is 'M' or 'm') return $"{styleId} (Male)";
            if (styleId[0] is 'F' or 'f') return $"{styleId} (Female)";
        }
        return styleId;
    }

    private bool HasAnyStyleFilesRemaining()
    {
        try
        {
            if (!Directory.Exists(StylesRoot)) return false;
            foreach (string file in Directory.EnumerateFiles(StylesRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(stem)
                    && StorePath.IsSafeVoiceId(stem)
                    && stem.Length == stem.Trim().Length)
                {
                    return true;
                }
            }
            return false;
        }
        catch { return true; }
    }

    private async Task PruneAsync(
        string voicePath,
        Manifest manifest,
        bool voiceExistedBefore,
        bool modelExistedBefore,
        CancellationToken ct)
    {
        try
        {
            string fullVoicePath = Path.GetFullPath(voicePath);
            bool allSharedVerified = true;
            bool voiceVerified = false;

            foreach (var entry in manifest.Files)
            {
                if (!IsUnderSupertonicDirs(entry.Path, out string? full) || full is null)
                    continue;

                bool isVoiceFile = string.Equals(full, fullVoicePath, StorePath.PathComparison);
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

            if (voiceVerified && allSharedVerified && IsModelInstalled())
                return;

            if (!voiceExistedBefore && File.Exists(fullVoicePath))
            {
                try { File.Delete(fullVoicePath); } catch { }
            }

            // On a clean store where no working Supertonic model existed before and no style
            // remains, reclaim any verified shared ONNX files downloaded by this failed/cancelled
            // attempt (preserving *.part files for Range resume) so ~398 MB is never stranded.
            if (!modelExistedBefore && !HasAnyStyleFilesRemaining())
            {
                foreach (var entry in manifest.Files)
                {
                    if (!IsUnderSupertonicDirs(entry.Path, out string? full) || full is null)
                        continue;
                    if (File.Exists(full))
                    {
                        try { File.Delete(full); } catch { }
                    }
                }
            }

            TryDeleteEmptyDir(OnnxRoot);
            TryDeleteEmptyDir(StylesRoot);
        }
        catch { /* concurrent writer; store rule still holds */ }
    }

    private bool IsUnderSupertonicDirs(string relativePath, out string? fullPath)
    {
        fullPath = StorePath.Under(_modelsRoot, relativePath);
        if (fullPath is null) return false;

        string onnxPrefix = Path.GetFullPath(OnnxRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string stylesPrefix = Path.GetFullPath(StylesRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(onnxPrefix, StorePath.PathComparison)
               || fullPath.StartsWith(stylesPrefix, StorePath.PathComparison);
    }

    private long TryDeleteOnnxDir()
    {
        try
        {
            string? safeOnnx = StorePath.Under(_modelsRoot, OnnxFolderName);
            if (safeOnnx is null || !Directory.Exists(safeOnnx)) return 0;

            long len = new DirectoryInfo(safeOnnx)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
            Directory.Delete(safeOnnx, recursive: true);
            return len;
        }
        catch { return 0; }
    }

    private static void TryDeleteEmptyDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    private static bool TryParseEntry(
        ManifestEntry? entry,
        out string folder,
        out string fileName,
        out ManifestEntry? sanitized)
    {
        folder = "";
        fileName = "";
        sanitized = null;
        if (entry is null || string.IsNullOrWhiteSpace(entry.Path)) return false;
        if (!IsHttpOrHttpsUrl(entry.Url)) return false;

        string raw = entry.Path.Trim().Replace('\\', '/');
        if (raw.StartsWith('/') || Path.IsPathRooted(entry.Path)) return false;

        if (raw.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            raw = raw["models/".Length..];

        string[] segments = raw.Split('/');
        if (segments.Length != 2) return false;

        string segFolder = segments[0];
        string segFile = segments[1];
        if (!string.Equals(segFolder, OnnxFolderName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(segFolder, StylesFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!StorePath.IsSafeFileName(segFile) || segFile.Length != segFile.Trim().Length)
            return false;

        folder = string.Equals(segFolder, OnnxFolderName, StringComparison.OrdinalIgnoreCase)
            ? OnnxFolderName
            : StylesFolderName;
        fileName = segFile;
        sanitized = new ManifestEntry
        {
            Path = $"{folder}/{fileName}",
            Url = entry.Url.Trim(),
            Mirrors = entry.Mirrors?.Where(IsHttpOrHttpsUrl).Select(m => m.Trim()).ToList() ?? [],
            Sha256 = entry.Sha256 ?? "",
            Bytes = entry.Bytes,
        };
        return true;
    }

    private static bool IsHttpOrHttpsUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}
