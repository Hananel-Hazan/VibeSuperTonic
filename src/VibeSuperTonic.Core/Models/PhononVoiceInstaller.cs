using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// On-demand installer and remover for Phonon 31M voices under <c>models/phonon/</c>.
///
/// <para>Layout matches Stage 0B expectations across <c>HostConfig</c>, <c>ModelSet</c>,
/// <c>DaemonServer.Voices</c>, and <c>SpeechD.InstalledVoices</c>:</para>
/// <code>
///     models/phonon/model_int8.onnx
///                  /model_int8.onnx_data
///                  /mimi_decoder.onnx
///                  /mimi_decoder.onnx_data
///                  /tokenizer.json
///                  /model.onnx           (optional FP32)
///                  /model.onnx_data      (optional FP32)
///                  /voices/&lt;voiceId&gt;.bin (~256 KB per voice)
/// </code>
///
/// <para>Follows <see cref="PiperVoiceInstaller"/>'s hardened Stage 1 discipline:
/// <see cref="StorePath.IsSafeVoiceId"/> + <see cref="StorePath.Under"/> on every path,
/// sequential <see cref="ModelDownloader"/> SHA-256 verification before atomic rename,
/// pruning of unverified voice and shared model artifacts on failure or cancellation,
/// and automatic reclamation of shared weights when the last Phonon voice is removed.</para>
/// </summary>
public sealed class PhononVoiceInstaller : VoiceInstallerBase
{
    public const string StoreFolderName = PhononAssets.FolderName;
    public const string VoicesSubfolder = PhononAssets.VoicesSubfolder;

    public PhononVoiceInstaller(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
        : base(modelsRoot, downloaders)
    {
    }

    public string StoreRoot => PhononAssets.DirectoryFor(_modelsRoot);
    public string VoicesRoot => PhononAssets.VoicesDirectoryFor(_modelsRoot);

    /// <summary>
    /// Full disk path for <paramref name="voiceId"/> (<c>models/phonon/voices/&lt;id&gt;.bin</c>).
    /// Throws <see cref="ArgumentException"/> on unsafe voice IDs.
    /// </summary>
    public string VoiceFilePath(string voiceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        if (!StorePath.IsSafeVoiceId(voiceId))
            throw new ArgumentException(
                $"'{voiceId}' is not a safe Phonon voice id — contains path separators or relative-path tokens.",
                nameof(voiceId));

        string? path = StorePath.Under(VoicesRoot, voiceId.Trim() + ".bin");
        if (path is null)
            throw new ArgumentException(
                $"Voice path for '{voiceId}' escapes the Phonon store root.",
                nameof(voiceId));
        return path;
    }

    /// <summary>True when shared Phonon engine assets for <paramref name="precision"/> (or any precision when null) are complete on disk.</summary>
    public bool IsModelInstalled(string? precision = null) =>
        string.IsNullOrWhiteSpace(precision)
            ? PhononAssets.HasAnyModelAssets(_modelsRoot)
            : PhononAssets.HasPrecisionAssets(_modelsRoot, EngineCapabilities.Phonon.ResolvePrecision(precision));

    /// <summary>True when <paramref name="voiceId"/>'s <c>.bin</c> file AND required shared model assets are installed.</summary>
    public bool IsInstalled(string voiceId, string? precision = null)
    {
        if (!StorePath.IsSafeVoiceId(voiceId)) return false;
        if (!IsModelInstalled(precision)) return false;
        string? voicePath = PhononAssets.VoicePathFor(_modelsRoot, voiceId);
        return voicePath is not null && File.Exists(voicePath);
    }

    /// <summary>Ordered installed Phonon voice IDs (empty if shared model files are incomplete).</summary>
    public IReadOnlyList<string> Installed()
    {
        if (!IsModelInstalled())
            return Array.Empty<string>();
        return ScanVoiceIds(VoicesRoot, "*.bin");
    }

    /// <summary>Bytes occupied on disk by <paramref name="voiceId"/>'s prompt file (0 if absent or unsafe).</summary>
    public long BytesOnDisk(string voiceId)
    {
        try
        {
            if (!StorePath.IsSafeVoiceId(voiceId)) return 0;
            string? path = PhononAssets.VoicePathFor(_modelsRoot, voiceId);
            return path is not null && File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch { return 0; }
    }

    /// <summary>Download and SHA-256 verify a Phonon voice and its shared engine pack.</summary>
    public async Task<VoiceInstallResult> InstallAsync(
        PhononCatalogVoice voice,
        PhononCatalog catalog,
        IProgress<string>? log,
        IProgress<DownloadProgress>? bytes,
        CancellationToken ct,
        string? precision = null)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(catalog);

        if (!StorePath.IsSafeVoiceId(voice.Id))
            return new VoiceInstallResult(false, voice.Id ?? "",
                $"the catalog entry '{voice.Id}' is not a safe Phonon voice id. Nothing was downloaded.");

        string expectedVoiceFile = voice.Id.Trim() + ".bin";
        if (voice.Files is not { Count: 1 }
            || voice.Files[0] is null
            || !StorePath.IsSafeFileName(voice.Files[0].Name)
            || !string.Equals(voice.Files[0].Name, expectedVoiceFile, StringComparison.Ordinal))
        {
            return new VoiceInstallResult(false, voice.Id,
                $"the catalog entry '{voice.Id}' does not match expected voice file '{expectedVoiceFile}'. Nothing was downloaded.");
        }

        string resolvedPrecision = EngineCapabilities.Phonon.ResolvePrecision(precision);

        Manifest manifest;
        try
        {
            manifest = PhononCatalog.ManifestFor(voice, catalog, resolvedPrecision);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare Phonon manifest for '{voice.Id}': {ex.Message}");
        }

        string voicePath = VoiceFilePath(voice.Id);

        try
        {
            Directory.CreateDirectory(StoreRoot);
            Directory.CreateDirectory(VoicesRoot);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare Phonon store directory: {ex.Message}");
        }

        if (!PrepareManifestDirectories(manifest, voice.Id, "Phonon store", out string? dirErr))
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
                $"{voice.Id} downloaded but required Phonon files are missing under {StoreRoot}", StoreRoot);
        }

        return new VoiceInstallResult(true, voice.Id,
            $"{voice.Id} installed — {voice.SizeSummary()}, {voice.Licence.Name}", voicePath);
    }

    /// <summary>
    /// Remove a Phonon voice prompt <c>.bin</c>. When no other Phonon voices remain installed,
    /// also reclaims the shared <c>models/phonon/</c> ONNX weights and tokenizer.
    /// </summary>
    public VoiceInstallResult Remove(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return new VoiceInstallResult(false, voiceId ?? "", "no voice named");

        if (!StorePath.IsSafeVoiceId(voiceId))
            return new VoiceInstallResult(false, voiceId.Trim(),
                $"'{voiceId.Trim()}' is not a safe voice id — contains path separators or relative-path tokens. Nothing was removed.");

        string id = voiceId.Trim();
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

        // Reclaim shared models/phonon/ weights (~79–200 MB) if no Phonon voice remains.
        if (!HasAnyVoiceFiles(VoicesRoot, "*.bin"))
        {
            freed += TryDeleteDirectoryIfUnder(StoreRoot, StoreRoot);
        }

        return new VoiceInstallResult(true, id, $"{id} removed — {FormatFreedBytes(freed)} freed", StoreRoot);
    }

    /// <summary>
    /// Prune any unverified/corrupt files under <c>models/phonon/</c> after a failed or cancelled
    /// install (preserving <c>.part</c> files for resume), ensuring a half-installed voice never
    /// remains visible to the store.
    /// </summary>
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

            if (voiceVerified && allSharedVerified && PhononAssets.HasPrecisionAssets(_modelsRoot, resolvedPrecision))
                return;

            // Remove the voice prompt if shared dependencies are incomplete/corrupt
            // (preserving a pre-existing working voice file if this was a manual re-install).
            if (!voiceExistedBefore && File.Exists(fullVoicePath))
            {
                try { File.Delete(fullVoicePath); } catch { }
            }

            // If no other installed Phonon voices rely on shared assets (and no working shared
            // model existed prior to this attempt), prune any non-.part shared files left behind
            // by this failed/cancelled install so we never strand 79-165 MB of orphan weights.
            if (!modelExistedBefore && !HasAnyVoiceFiles(VoicesRoot, "*.bin"))
            {
                DeleteManifestFilesUnderPrefix(manifest, storePrefix);
            }

            TryDeleteEmptyDir(VoicesRoot);
            TryDeleteEmptyDir(StoreRoot);
        }
        catch { /* concurrent writer; store rule still holds */ }
    }
}
