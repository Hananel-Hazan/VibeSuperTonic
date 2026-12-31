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
public sealed class BlueTtsVoiceInstaller : VoiceInstallerBase
{
    public const string StoreFolderName = BlueTtsAssets.FolderName;
    public const string VoicesSubfolder = BlueTtsAssets.VoicesFolderName;

    public BlueTtsVoiceInstaller(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
        : base(modelsRoot, downloaders)
    {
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
        if (!IsModelInstalled())
            return Array.Empty<string>();
        return ScanVoiceIds(VoicesRoot, "*.json");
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
        if (!await RunDownloadWithPruneAsync(
                manifest, log, bytes, ct,
                () => PruneAsync(voicePath, manifest, resolvedPrecision, voiceExistedBefore, modelExistedBefore, CancellationToken.None)))
        {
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

        if (!await RunDownloadWithPruneAsync(
                manifest, log, bytes, ct,
                () => PrunePackAsync(manifest, CancellationToken.None)))
        {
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

        if (!HasAnyVoiceFiles(VoicesRoot, "*.json"))
        {
            freed += TryDeleteDirectoryIfUnder(StoreRoot, StoreRoot);
        }

        return new VoiceInstallResult(true, id, $"{id} removed — {FormatFreedBytes(freed)} freed", StoreRoot);
    }

    private bool PrepareDirectories(Manifest manifest, out string? error)
    {
        try
        {
            Directory.CreateDirectory(StoreRoot);
            Directory.CreateDirectory(VoicesRoot);
            return PrepareManifestDirectories(manifest, StoreFolderName, "BlueTTS store", out error);
        }
        catch (Exception ex)
        {
            error = $"cannot prepare BlueTTS store directory: {ex.Message}";
            return false;
        }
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

            var (allSharedVerified, voiceVerified) =
                await VerifyAndDeleteCorruptUnderStoreAsync(manifest, storePrefix, fullVoicePath, ct);

            if (voiceVerified && allSharedVerified && BlueTtsAssets.IsCoreInstalled(_modelsRoot, resolvedPrecision))
                return;

            if (!voiceExistedBefore && File.Exists(fullVoicePath))
                try { File.Delete(fullVoicePath); } catch { }

            if (!modelExistedBefore && !HasAnyVoiceFiles(VoicesRoot, "*.json"))
                DeleteManifestFilesUnderPrefix(manifest, storePrefix);

            TryDeleteEmptyDir(BlueTtsAssets.RenikudDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(BlueTtsAssets.Polyg2pDataDirectoryFor(_modelsRoot));
            TryDeleteEmptyDir(VoicesRoot);
            TryDeleteEmptyDir(StoreRoot);
        }
        catch { }
    }
}
