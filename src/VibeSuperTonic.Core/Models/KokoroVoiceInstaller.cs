using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// On-demand per-voice installer and remover for Kokoro 82M under <c>models/kokoro/</c>.
///
/// <para>Follows <see cref="PiperVoiceInstaller"/>'s hardened Stage 1 security &amp; atomicity
/// discipline:</para>
/// <list type="bullet">
///   <item>Every voice id and filename is gated by <see cref="StorePath.IsSafeVoiceId"/>,
///   <see cref="StorePath.IsSafeFileName"/>, and <see cref="StorePath.Under"/> before any
///   filesystem operation.</item>
///   <item>Downloads run through Core's <see cref="ModelDownloader"/> with <c>maxConcurrency: 1</c>
///   (shared ONNX model -> required lexicons -> voice <c>.bin</c>) and SHA-256 verification
///   before atomic move.</item>
///   <item>Failed or cancelled installs prune any corrupt/unverified shared models, lexicons,
///   or voice <c>.bin</c> files while preserving <c>*.part</c> files for Range resume and
///   never touching verified shared files belonging to already-installed voices.</item>
///   <item>Removing a voice deletes only its <c>.bin</c>; removing the last Kokoro voice also
///   reclaims shared <c>models/kokoro/*.onnx</c> weights and lexicons (and removing the last
///   <c>zh</c> or <c>ja</c> voice reclaims that language's lexicon).</item>
/// </list>
/// </summary>
public sealed class KokoroVoiceInstaller
{
    public const string StoreFolderName = KokoroAssets.StoreFolderName;

    private readonly string _modelsRoot;
    private readonly Func<Manifest, ModelDownloader> _downloaders;

    public KokoroVoiceInstaller(string modelsRoot, Func<Manifest, ModelDownloader>? downloaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _downloaders = downloaders ?? (m => new ModelDownloader(modelsRoot, m, maxConcurrency: 1));
    }

    public string StoreRoot => KokoroAssets.DirectoryFor(_modelsRoot);
    public string VoicesRoot => KokoroAssets.VoicesDirectoryFor(_modelsRoot);
    public string LexiconsRoot => KokoroAssets.LexiconsDirectoryFor(_modelsRoot);

    /// <summary>
    /// True when <paramref name="voiceId"/> has both a Kokoro ONNX model (for <paramref name="precision"/>
    /// or any installed Kokoro model if null/auto) AND <c>models/kokoro/voices/&lt;voiceId&gt;.bin</c>.
    /// </summary>
    public bool IsInstalled(string voiceId, string? precision = null)
    {
        if (!StorePath.IsSafeVoiceId(voiceId)) return false;
        if (!KokoroAssets.HasModelOnDisk(_modelsRoot, precision)) return false;
        string? binPath = KokoroAssets.VoicePathFor(_modelsRoot, voiceId);
        return binPath is not null && File.Exists(binPath);
    }

    /// <summary>Installed Kokoro bare voice ids, ordered.</summary>
    public IReadOnlyList<string> Installed()
    {
        try
        {
            if (!KokoroAssets.HasModelOnDisk(_modelsRoot) || !Directory.Exists(VoicesRoot))
                return Array.Empty<string>();

            return Directory.EnumerateFiles(VoicesRoot, "*.bin", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(id => !string.IsNullOrEmpty(id) && StorePath.IsSafeVoiceId(id) && id!.Length == id.Trim().Length)
                .Select(id => id!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Size in bytes of this voice's <c>.bin</c> file on disk, or 0 when absent.</summary>
    public long VoiceBytesOnDisk(string voiceId)
    {
        try
        {
            string? path = KokoroAssets.VoicePathFor(_modelsRoot, voiceId);
            return path is not null && File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch { return 0; }
    }

    /// <summary>Download and verify a Kokoro voice (plus shared model &amp; required lexicon if missing).</summary>
    public async Task<VoiceInstallResult> InstallAsync(
        KokoroCatalogVoice voice,
        KokoroCatalog catalog,
        string? precision = null,
        bool includeOptionalLexicon = false,
        IProgress<string>? log = null,
        IProgress<DownloadProgress>? bytes = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(catalog);

        if (!StorePath.IsSafeVoiceId(voice.Id))
            return new VoiceInstallResult(false, voice.Id ?? "",
                $"the Kokoro catalog entry '{voice.Id}' is not a safe voice id. Nothing was downloaded.");

        if (voice.File is null || !StorePath.IsSafeFileName(voice.File.Name))
            return new VoiceInstallResult(false, voice.Id,
                $"the Kokoro catalog entry '{voice.Id}' names an unsafe voice file. Nothing was downloaded.");

        string resolvedPrecision = EngineCapabilities.Kokoro.ResolvePrecision(precision);

        Manifest manifest;
        try
        {
            manifest = catalog.ManifestFor(voice, resolvedPrecision, includeOptionalLexicon);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot prepare Kokoro manifest for '{voice.Id}': {ex.Message}");
        }

        try
        {
            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } targetPath)
                    return new VoiceInstallResult(false, voice.Id,
                        $"the Kokoro catalog entry '{voice.Id}' names a path escaping the models directory. Nothing was downloaded.");
                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
            }
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, voice.Id,
                $"cannot create Kokoro store directory under {StoreRoot}: {ex.Message}");
        }

        string? existingVoicePath = KokoroAssets.VoicePathFor(_modelsRoot, voice.Id);
        bool voiceExistedBefore = existingVoicePath is not null && File.Exists(existingVoicePath);

        bool ok;
        try
        {
            ok = await _downloaders(manifest).EnsureAllAsync(log, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            await PruneAsync(voice, manifest, resolvedPrecision, voiceExistedBefore, CancellationToken.None);
            throw;
        }

        if (!ok)
        {
            await PruneAsync(voice, manifest, resolvedPrecision, voiceExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} did not install — no source produced a verified file", VoicesRoot);
        }

        // Belt-and-braces verification that every manifest file landed where the store expects it.
        bool allPresent = true;
        foreach (var entry in manifest.Files)
        {
            if (StorePath.Under(_modelsRoot, entry.Path) is not { } full || !File.Exists(full))
            {
                allPresent = false;
                break;
            }
        }

        if (!allPresent || !IsInstalled(voice.Id, resolvedPrecision))
        {
            await PruneAsync(voice, manifest, resolvedPrecision, voiceExistedBefore, CancellationToken.None);
            return new VoiceInstallResult(false, voice.Id,
                $"{voice.Id} downloaded but is not where the Kokoro store looks ({StoreRoot})", StoreRoot);
        }

        string voicePath = KokoroAssets.VoicePathFor(_modelsRoot, voice.Id)!;
        return new VoiceInstallResult(true, voice.Id,
            $"{voice.Id} installed ({resolvedPrecision}, 24 kHz) — {voice.Licence.Name}", voicePath);
    }

    /// <summary>
    /// Remove a Kokoro voice <c>.bin</c>. When no Kokoro voices remain installed,
    /// also reclaims shared <c>models/kokoro/*.onnx</c> weights and lexicons; when no
    /// voices for a CJK language (<c>zh</c>/<c>ja</c>) remain, reclaims that lexicon pack.
    /// </summary>
    public VoiceInstallResult Remove(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return new VoiceInstallResult(false, voiceId ?? "", "no Kokoro voice named");

        if (!StorePath.IsSafeVoiceId(voiceId))
            return new VoiceInstallResult(false, voiceId.Trim(),
                $"'{voiceId.Trim()}' is not a safe Kokoro voice id. Nothing was removed.");

        string id = voiceId.Trim();
        string? voicePath = KokoroAssets.VoicePathFor(_modelsRoot, id);
        if (voicePath is null || !File.Exists(voicePath))
            return new VoiceInstallResult(false, id, $"{id} is not installed");

        long freed = VoiceBytesOnDisk(id);
        try
        {
            File.Delete(voicePath);
        }
        catch (Exception ex)
        {
            return new VoiceInstallResult(false, id, $"could not remove {id}: {ex.Message}", voicePath);
        }

        var remaining = Installed();
        string removedLang = KokoroVocab.LanguageFromVoiceId(id);

        if (remaining.Count == 0)
        {
            // No Kokoro voices remain: reclaim shared ONNX weights and lexicons safely under models/kokoro/.
            freed += TryDeleteFile(KokoroAssets.ModelPathFor(_modelsRoot, EngineCapabilities.PrecisionFp32));
            freed += TryDeleteFile(KokoroAssets.ModelPathFor(_modelsRoot, EngineCapabilities.PrecisionInt8));
            freed += TryDeleteDirIfUnderStore(LexiconsRoot);
            TryDeleteEmptyDir(VoicesRoot);
            TryDeleteEmptyDir(StoreRoot);
        }
        else if (removedLang is "zh" or "ja"
                 && !remaining.Any(v => KokoroVocab.LanguageFromVoiceId(v) == removedLang))
        {
            // Reclaim CJK lexicon files when the last voice of that CJK language is removed.
            if (removedLang == "zh")
            {
                freed += TryDeleteFile(Path.Combine(LexiconsRoot, KokoroCjkDictPhonemizer.ZhPinyinFileName));
                freed += TryDeleteFile(Path.Combine(LexiconsRoot, KokoroCjkDictPhonemizer.ZhPhrasesFileName));
            }
            else if (removedLang == "ja")
            {
                freed += TryDeleteFile(Path.Combine(LexiconsRoot, KokoroCjkDictPhonemizer.JaKanjiFileName));
                freed += TryDeleteFile(Path.Combine(LexiconsRoot, KokoroCjkDictPhonemizer.JaReadingsFileName));
            }
            TryDeleteEmptyDir(LexiconsRoot);
        }

        long freedMb = freed / (1024 * 1024);
        string sizeText = freedMb > 0 ? $"{freedMb} MB freed" : $"{Math.Max(1, freed / 1024)} KB freed";
        return new VoiceInstallResult(true, id, $"{id} removed — {sizeText}", voicePath);
    }

    private async Task PruneAsync(
        KokoroCatalogVoice voice,
        Manifest manifest,
        string resolvedPrecision,
        bool voiceExistedBefore,
        CancellationToken ct)
    {
        try
        {
            string storePrefix = Path.GetFullPath(StoreRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string? voiceFileFull = KokoroAssets.VoicePathFor(_modelsRoot, voice.Id);

            bool allDepsVerified = true;
            foreach (var entry in manifest.Files)
            {
                if (StorePath.Under(_modelsRoot, entry.Path) is not { } full)
                    continue;
                if (!full.StartsWith(storePrefix, StorePath.PathComparison))
                    continue;

                bool isVoiceFile = voiceFileFull is not null
                    && string.Equals(Path.GetFullPath(full), Path.GetFullPath(voiceFileFull), StorePath.PathComparison);

                if (!File.Exists(full))
                {
                    if (!isVoiceFile) allDepsVerified = false;
                    continue;
                }

                if (await ModelDownloader.VerifyAsync(full, entry, ct))
                    continue;

                if (!isVoiceFile) allDepsVerified = false;
                try { File.Delete(full); } catch { }
            }

            // Never leave a newly downloaded voice .bin visible if its shared model or required lexicon failed verification.
            if (!voiceExistedBefore
                && (!allDepsVerified || !IsInstalled(voice.Id, resolvedPrecision))
                && voiceFileFull is not null && File.Exists(voiceFileFull))
            {
                try { File.Delete(voiceFileFull); } catch { }
            }

            // M4: On a clean store where the first voice .bin failed/cancelled, reclaim verified shared
            // model*.onnx and lexicon files from this failed manifest so 92-325 MB of orphans aren't
            // stranded with 0 installed voices (preserving *.part files for Range resume and NEVER
            // touching shared assets when any other voice .bin is already installed).
            if (!HasAnyVoiceFilesRemaining())
            {
                foreach (var entry in manifest.Files)
                {
                    if (StorePath.Under(_modelsRoot, entry.Path) is not { } full)
                        continue;
                    if (!full.StartsWith(storePrefix, StorePath.PathComparison))
                        continue;
                    if (File.Exists(full))
                    {
                        try { File.Delete(full); } catch { }
                    }
                }
                TryDeleteEmptyDir(LexiconsRoot);
                TryDeleteEmptyDir(VoicesRoot);
                TryDeleteEmptyDir(StoreRoot);
            }
        }
        catch { /* concurrent writer; store's rule still holds */ }
    }

    private bool HasAnyVoiceFilesRemaining()
    {
        try
        {
            if (!Directory.Exists(VoicesRoot)) return false;
            foreach (string file in Directory.EnumerateFiles(VoicesRoot, "*.bin", SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(id) && StorePath.IsSafeVoiceId(id) && id.Length == id.Trim().Length)
                    return true;
            }
            return false;
        }
        catch { return true; }
    }

    private static long TryDeleteFile(string path)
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

    private long TryDeleteDirIfUnderStore(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            string storePrefix = Path.GetFullPath(StoreRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(dir);
            if (!full.StartsWith(storePrefix, StorePath.PathComparison)) return 0;

            long len = new DirectoryInfo(full)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
            Directory.Delete(full, recursive: true);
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
}
