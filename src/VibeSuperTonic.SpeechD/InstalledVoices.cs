using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;

namespace VibeSuperTonic.SpeechD;

/// <summary>
/// What is installed, read from the models directory — the filesystem half of
/// S3, kept apart from <see cref="VoiceList"/> so the mapping it feeds can be
/// tested without one.
///
/// <para><b>The disk, not the daemon.</b> <c>vst-ctl voices</c> would answer this
/// question more completely, and asking it would be wrong: speech-dispatcher
/// starts its modules when the session starts and clients ask for the voice list
/// immediately, so routing that through <c>vst-ctl</c> would boot an 830 MB
/// daemon on every login of every user who has this module installed — including
/// the ones who never speak a word through it. <c>--no-start</c> is not the way
/// out either: it would answer "no voices" in exactly the situation that is
/// normal at login, which is trap 14's silent-install failure with a voice list
/// attached.</para>
///
/// <para>The enumeration itself is Core's, and deliberately: the same
/// <see cref="PiperVoiceInstaller"/> the Voices tab and <c>vst-ctl</c> read
/// through, whose remarks already promise it answers "on a machine where nothing
/// is running". That is what makes this list and the tab's one surface rather
/// than two.</para>
/// </summary>
internal sealed class InstalledVoices
{
    private readonly string _modelsRoot;
    private readonly object _gate = new();
    private (string Path, long Ticks, long Length)[]? _cachedStamp;
    private IReadOnlyList<SpeechdVoice>? _cached;

    internal int RebuildCount { get; private set; }

    internal InstalledVoices(string modelsRoot) => _modelsRoot = modelsRoot;

    /// <summary>
    /// Read the store and build the rows.
    ///
    /// <para><b>Never throws.</b> This is called from inside a protocol reply, and
    /// an exception here would desynchronise the stream — which is the failure
    /// that makes speech-dispatcher refuse to start at all, taking the user's
    /// working espeak-ng with it. An unreadable store is an empty list.</para>
    /// </summary>
    private static readonly string[] AllSupertonicLanguageCodes =
        SupertonicLanguages.All.Select(l => l.Code).ToArray();

    internal IReadOnlyList<SpeechdVoice> Read()
    {
        try
        {
            var (stamp, styles, piperVoices, kokoroVoices, phononVoices, blueTtsVoices) = SnapshotStore();
            lock (_gate)
            {
                if (_cached is not null && _cachedStamp is not null
                    && stamp.AsSpan().SequenceEqual(_cachedStamp))
                {
                    return _cached;
                }

                RebuildCount++;
                var built = VoiceList.Build(
                    styles, piperVoices, AllSupertonicLanguageCodes,
                    kokoroVoices, phononVoices, blueTtsVoices);
                _cachedStamp = stamp;
                _cached = built;
                return built;
            }
        }
        catch
        {
            return Array.Empty<SpeechdVoice>();
        }
    }

    private ((string Path, long Ticks, long Length)[] Stamp,
        IReadOnlyList<string> Styles,
        IReadOnlyList<string> PiperVoices,
        IReadOnlyList<string> KokoroVoices,
        IReadOnlyList<string> PhononVoices,
        IReadOnlyList<string> BlueTtsVoices)
        SnapshotStore()
    {
        var entries = new List<(string Path, long Ticks, long Length)>();
        var styles = new List<string>();
        var piper = new List<string>();
        var kokoro = new List<string>();
        var phonon = new List<string>();
        var blueTts = new List<string>();

        try
        {
            var stylesDir = new DirectoryInfo(Path.Combine(_modelsRoot, SupertonicVoiceStore.StylesFolderName));
            if (stylesDir.Exists)
            {
                entries.Add(("styles:", stylesDir.LastWriteTimeUtc.Ticks, 0));
                foreach (var f in stylesDir.EnumerateFiles("*.json").OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    try
                    {
                        entries.Add(("style:" + f.Name, f.LastWriteTimeUtc.Ticks, f.Length));
                        string stem = Path.GetFileNameWithoutExtension(f.Name);
                        if (!string.IsNullOrEmpty(stem)) styles.Add(stem);
                    }
                    catch { /* vanished mid-scan */ }
                }
            }
        }
        catch { /* unreadable styles directory */ }

        try
        {
            var piperDir = new DirectoryInfo(Path.Combine(_modelsRoot, PiperVoiceInstaller.StoreFolderName));
            if (piperDir.Exists)
            {
                entries.Add(("piper:", piperDir.LastWriteTimeUtc.Ticks, 0));
                foreach (var sub in piperDir.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    try
                    {
                        if (!StorePath.IsSafeVoiceId(sub.Name) || sub.Name.Length != sub.Name.Trim().Length) continue;
                        entries.Add(("pdir:" + sub.Name, sub.LastWriteTimeUtc.Ticks, 0));
                        var onnx = new FileInfo(Path.Combine(sub.FullName, sub.Name + ".onnx"));
                        bool hasOnnx = onnx.Exists;
                        if (hasOnnx)
                            entries.Add(("ponnx:" + sub.Name, onnx.LastWriteTimeUtc.Ticks, onnx.Length));
                        var cfg = new FileInfo(Path.Combine(sub.FullName, sub.Name + ".onnx.json"));
                        bool hasCfg = cfg.Exists;
                        if (hasCfg)
                            entries.Add(("pcfg:" + sub.Name, cfg.LastWriteTimeUtc.Ticks, cfg.Length));
                        if (hasOnnx && hasCfg)
                            piper.Add(sub.Name);
                    }
                    catch { /* vanished mid-scan */ }
                }
            }
        }
        catch { /* unreadable piper directory */ }

        ScanEngineVoices("kokoro", ["*.bin"], entries, kokoro);
        ScanEngineVoices("phonon", ["*.bin", "*.json"], entries, phonon);
        ScanEngineVoices("bluetts", ["*.json", "*.bin"], entries, blueTts);

        return (entries.ToArray(), styles, piper, kokoro, phonon, blueTts);
    }

    private void ScanEngineVoices(
        string folder,
        string[] voicePatterns,
        List<(string Path, long Ticks, long Length)> entries,
        List<string> target)
    {
        try
        {
            var engineDir = new DirectoryInfo(Path.Combine(_modelsRoot, folder));
            if (!engineDir.Exists) return;

            entries.Add((folder + ":", engineDir.LastWriteTimeUtc.Ticks, 0));
            bool hasOnnx = false;
            bool hasRealPhononMarker = false;
            foreach (var f in engineDir.EnumerateFiles("*.onnx").OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                try
                {
                    hasOnnx = true;
                    entries.Add((folder + ":onnx:" + f.Name, f.LastWriteTimeUtc.Ticks, f.Length));
                    if (folder == "phonon"
                        && (string.Equals(f.Name, PhononAssets.Int8ModelFileName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.Name, PhononAssets.Fp32ModelFileName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.Name, PhononAssets.MimiDecoderFileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        hasRealPhononMarker = true;
                    }
                }
                catch { /* vanished mid-scan */ }
            }

            bool engineReady = hasOnnx;
            if (folder == "phonon" && hasRealPhononMarker)
            {
                // Fold companion external-data and tokenizer files into the stamp so completing
                // a partial Phonon install invalidates the cache immediately.
                foreach (string companion in new[]
                {
                    PhononAssets.Int8ModelDataFileName,
                    PhononAssets.Fp32ModelDataFileName,
                    PhononAssets.MimiDecoderDataFileName,
                    PhononAssets.TokenizerFileName,
                })
                {
                    try
                    {
                        var cf = new FileInfo(Path.Combine(engineDir.FullName, companion));
                        if (cf.Exists)
                            entries.Add((folder + ":dep:" + cf.Name, cf.LastWriteTimeUtc.Ticks, cf.Length));
                    }
                    catch { /* vanished mid-scan */ }
                }
                engineReady = PhononAssets.HasAnyModelAssets(_modelsRoot);
            }

            var voicesDir = new DirectoryInfo(Path.Combine(engineDir.FullName, "voices"));
            if (!voicesDir.Exists) return;

            entries.Add((folder + ":voices:", voicesDir.LastWriteTimeUtc.Ticks, 0));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pattern in voicePatterns)
            {
                foreach (var vf in voicesDir.EnumerateFiles(pattern).OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    try
                    {
                        entries.Add((folder + ":v:" + vf.Name, vf.LastWriteTimeUtc.Ticks, vf.Length));
                        if (!engineReady) continue;
                        string stem = Path.GetFileNameWithoutExtension(vf.Name);
                        if (!string.IsNullOrEmpty(stem) && StorePath.IsSafeVoiceId(stem) && seen.Add(stem))
                            target.Add(stem);
                    }
                    catch { /* vanished mid-scan */ }
                }
            }
        }
        catch { /* unreadable engine directory */ }
    }
}
