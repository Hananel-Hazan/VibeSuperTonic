using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// On-demand installer and remover for BlueTTS V3 voices, optional Hebrew
/// <c>RenikudPlus</c> G2P pack, and optional Stage 4B <c>reference_encoder.onnx</c>
/// voice-cloning pack under <c>models/bluetts/</c>.
///
/// <para>Layout:</para>
/// <code>
///     models/bluetts/duration_predictor_style.onnx
///                   /text_encoder.onnx
///                   /vector_estimator.int8.onnx   (default INT8)
///                   /vector_estimator.onnx        (optional FP32)
///                   /vocoder.onnx
///                   /tts.json
///                   /vocab.json
///                   /reference_encoder.onnx       (optional Stage 4B cloning)
///                   /polyg2p_data/en.lex, en.g2p, en-large.g2p, ru_*.lex
///                   /renikud/model_int8.onnx      (optional on-demand Hebrew G2P)
///                   /voices/&lt;voiceId&gt;.json       (built-in + local cloned voices)
/// </code>
/// </summary>
public sealed class BlueTtsVoiceInstaller
{
    public const string StoreFolderName = BlueTtsAssets.FolderName;
    public const string VoicesSubfolder = BlueTtsAssets.VoicesFolderName;

    private readonly string _modelsRoot;
    private readonly Func<Manifest, ModelDownloader> _downloaders;

    public BlueTtsVoiceInstaller(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _downloaders = downloaders ?? (m => new ModelDownloader(modelsRoot, m, maxConcurrency: 1));
    }

    public string StoreRoot => BlueTtsAssets.DirectoryFor(_modelsRoot);
    public string VoicesRoot => BlueTtsAssets.VoicesDirectoryFor(_modelsRoot);

    public string VoiceFilePath(string voiceId) =>
        BlueTtsAssets.VoicePathFor(_modelsRoot, voiceId);

    public bool IsModelInstalled(string? precision = null) =>
        BlueTtsAssets.IsCoreInstalled(_modelsRoot, precision);

    public bool HasHebrewPack => BlueTtsAssets.HasHebrewPack(_modelsRoot);
    public bool HasReferenceEncoder => BlueTtsAssets.HasReferenceEncoder(_modelsRoot);

    public bool IsInstalled(string voiceId, string? precision = null)
    {
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare)) return false;
        if (!IsModelInstalled(precision)) return false;
        string? p = StorePath.Under(VoicesRoot, bare + ".json");
        return p is not null && File.Exists(p);
    }

    public IReadOnlyList<string> Installed()
    {
        try
        {
            if (!IsModelInstalled() || !Directory.Exists(VoicesRoot))
                return Array.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            foreach (string file in Directory.EnumerateFiles(VoicesRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (StorePath.IsSafeVoiceId(id) && id.Length == id.Trim().Length && seen.Add(id))
                    ids.Add(id);
            }
            ids.Sort(StringComparer.Ordinal);
            return ids;
        }
        catch { return Array.Empty<string>(); }
    }

    public long BytesOnDisk(string voiceId)
    {
        try
        {
            string bare = VoiceId.Parse(voiceId).Bare;
            if (!StorePath.IsSafeVoiceId(bare)) return 0;
            string? p = StorePath.Under(VoicesRoot, bare + ".json");
            return p is not null && File.Exists(p) ? new FileInfo(p).Length : 0;
        }
        catch { return 0; }
    }

    /// <summary>Download and SHA-256 verify a BlueTTS voice and its core shared pack (plus optional Hebrew pack).</summary>
    public async Task<VoiceInstallResult> InstallAsync(
        BlueTtsCatalogVoice voice,
        BlueTtsCatalog catalog,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct,
        string? precision = null,
        bool includeHebrew = false)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(catalog);

        if (!StorePath.IsSafeVoiceId(voice.Id))
            return new VoiceInstallResult(false, voice.Id ?? "",
                $"the catalog entry '{voice.Id}' is not a safe BlueTTS voice id. Nothing was downloaded.");

        string resolvedPrecision = BlueTtsAssets.NormalizePrecision(precision);

        Manifest manifest;
        try
        {
            manifest = BlueTtsCatalog.ManifestFor(voice, catalog, resolvedPrecision, includeHebrew);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare BlueTTS manifest for '{voice.Id}': {ex.Message}");
        }

        string voicePath = VoiceFilePath(voice.Id);
        if (!PrepareDirectories(manifest, out string? dirErr))
            return new VoiceInstallResult(false, voice.Id, dirErr!);

        bool voiceExistedBefore = File.Exists(voicePath);
        bool modelExistedBefore = IsModelInstalled();
        bool ok;
        try
        {
            ok = await _downloaders(manifest).EnsureAllAsync(log, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            await PruneAsync(voicePath, manifest, resolvedPrecision, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            throw;
        }

        if (!ok)
        {
            await PruneAsync(voicePath, manifest, resolvedPrecision, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} did not install — no source produced a verified file", StoreRoot);
        }

        if (!IsInstalled(voice.Id, resolvedPrecision))
        {
            await PruneAsync(voicePath, manifest, resolvedPrecision, voiceExistedBefore, modelExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} downloaded but required BlueTTS files are missing under {StoreRoot}", StoreRoot);
        }

        return new VoiceInstallResult(true, voice.Id,
            $"{voice.Id} installed — {voice.SizeSummary()}, {voice.Licence.Name}", voicePath);
    }

    /// <summary>On-demand download of the optional RenikudPlus Hebrew G2P model (297 MB, Apache-2.0).</summary>
    public Task<VoiceInstallResult> InstallHebrewPackAsync(
        BlueTtsCatalog catalog,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct) =>
        InstallOptionalPackAsync(catalog, BlueTtsCatalog.HebrewDependencyId, "BlueTTS Hebrew G2P (RenikudPlus)", log, bytes, ct);

    /// <summary>On-demand download of the optional Stage 4B voice-cloning encoder (129 MB, MIT).</summary>
    public Task<VoiceInstallResult> InstallClonerAsync(
        BlueTtsCatalog catalog,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct) =>
        InstallOptionalPackAsync(catalog, BlueTtsCatalog.ClonerDependencyId, "BlueTTS Voice Cloner (reference_encoder)", log, bytes, ct);

    /// <summary>On-demand download of an optional shared BlueTTS precision pack (<c>bluetts-fp32</c> / <c>bluetts-int8</c>).</summary>
    public Task<VoiceInstallResult> InstallSharedPackAsync(
        BlueTtsCatalog catalog,
        string packId,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct) =>
        InstallOptionalPackAsync(catalog, packId, $"BlueTTS pack '{packId}'", log, bytes, ct);

    private async Task<VoiceInstallResult> InstallOptionalPackAsync(
        BlueTtsCatalog catalog,
        string packId,
        string displayName,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        Manifest manifest;
        try
        {
            manifest = BlueTtsCatalog.ManifestForPack(catalog, packId);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, packId, $"cannot prepare {displayName}: {ex.Message}");
        }

        if (!PrepareDirectories(manifest, out string? dirErr))
            return new VoiceInstallResult(false, packId, dirErr!);

        bool ok;
        try
        {
            ok = await _downloaders(manifest).EnsureAllAsync(log, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            await PrunePackAsync(manifest, CancellationToken.None);
            throw;
        }

        if (!ok)
        {
            await PrunePackAsync(manifest, CancellationToken.None);
            return new VoiceInstallResult(false, packId,
                $"{displayName} did not install — no source produced a verified file", StoreRoot);
        }

        return new VoiceInstallResult(true, packId, $"{displayName} installed", StoreRoot);
    }

    /// <summary>
    /// Remove a BlueTTS voice (built-in or local cloned). Reclaims all shared <c>models/bluetts/</c>
    /// assets (weights, <c>polyg2p_data/</c>, <c>renikud/</c>, <c>reference_encoder.onnx</c>)
    /// when no BlueTTS voices remain installed.
    /// </summary>
    public VoiceInstallResult Remove(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return new VoiceInstallResult(false, voiceId ?? "", "no voice named");

        string id = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(id))
            return new VoiceInstallResult(false, id,
                $"'{id}' is not a safe voice id — contains path separators or relative-path tokens. Nothing was removed.");

        string voicePath = VoiceFilePath(id);
        if (!File.Exists(voicePath))
            return new VoiceInstallResult(false, id, $"{id} is not installed");

        long freed = BytesOnDisk(id);
        try
        {
            File.Delete(voicePath);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, id, $"could not remove {id}: {ex.Message}", voicePath);
        }

        if (!HasAnyVoiceFilesRemaining())
        {
            try
            {
                if (Directory.Exists(StoreRoot))
                {
                    long sharedBytes = new DirectoryInfo(StoreRoot)
                        .EnumerateFiles("*", SearchOption.AllDirectories)
                        .Sum(f => f.Length);
                    Directory.Delete(StoreRoot, recursive: true);
                    freed += sharedBytes;
                }
            }
            catch { /* non-fatal; voice file is already deleted */ }
        }

        string freedLabel = freed >= 1024 * 1024
            ? $"{freed / (1024 * 1024)} MB"
            : $"{Math.Max(1, freed / 1024)} KB";
        return new VoiceInstallResult(true, id, $"{id} removed — {freedLabel} freed", StoreRoot);
    }

    private bool PrepareDirectories(Manifest manifest, out string? error)
    {
        try
        {
            Directory.CreateDirectory(StoreRoot);
            Directory.CreateDirectory(VoicesRoot);
            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } targetPath)
                {
                    error = $"catalog entry '{entry.Path}' escapes the models directory. Nothing was downloaded.";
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
            error = $"cannot prepare BlueTTS store directory: {ex.Message}";
            return false;
        }
    }

    private bool HasAnyVoiceFilesRemaining()
    {
        try
        {
            return Directory.Exists(VoicesRoot)
                   && Directory.EnumerateFiles(VoicesRoot, "*.json", SearchOption.TopDirectoryOnly).Any();
        }
        catch { return true; }
    }

    private async Task PrunePackAsync(Manifest manifest, CancellationToken ct)
    {
        try
        {
            string storePrefix = Path.GetFullPath(StoreRoot).TrimEnd(Path.DirectorySeparatorChar)
                                 + Path.DirectorySeparatorChar;
            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } full) continue;
                if (!full.StartsWith(storePrefix, StorePath.PathComparison)) continue;
                if (!File.Exists(full)) continue;
                if (!await ModelDownloader.VerifyAsync(full, entry, ct))
                    try { File.Delete(full); } catch { }
            }
            TryDeleteEmptyDir(BlueTtsAssets.RenikudDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(BlueTtsAssets.Polyg2pDataDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(VoicesRoot);
            TryDeleteEmptyDir(StoreRoot);
        }
        catch { }
    }

    private async Task PruneAsync(
        string voicePath,
        Manifest manifest,
        string resolvedPrecision,
        bool voiceExistedBefore,
        bool modelExistedBefore,
        CancellationToken ct)
    {
        try
        {
            string storePrefix = Path.GetFullPath(StoreRoot).TrimEnd(Path.DirectorySeparatorChar)
                                 + Path.DirectorySeparatorChar;
            string fullVoicePath = Path.GetFullPath(voicePath);

            bool allSharedVerified = true;
            bool voiceVerified = false;

            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } full) continue;
                if (!full.StartsWith(storePrefix, StorePath.PathComparison)) continue;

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

            if (voiceVerified && allSharedVerified && BlueTtsAssets.IsCoreInstalled(_modelsRoot, resolvedPrecision))
                return;

            if (!voiceExistedBefore && File.Exists(fullVoicePath))
                try { File.Delete(fullVoicePath); } catch { }

            if (!modelExistedBefore && !HasAnyVoiceFilesRemaining())
            {
                foreach (var entry in manifest.Files)
                {
                    if (StorePath.Under(_modelsRoot, entry.Path) is not { } full) continue;
                    if (!full.StartsWith(storePrefix, StorePath.PathComparison)) continue;
                    if (File.Exists(full))
                        try { File.Delete(full); } catch { }
                }
            }

            TryDeleteEmptyDir(BlueTtsAssets.RenikudDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(BlueTtsAssets.Polyg2pDataDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(VoicesRoot);
            TryDeleteEmptyDir(StoreRoot);
        }
        catch { }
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
}
