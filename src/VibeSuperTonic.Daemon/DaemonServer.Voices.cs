using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The three voice verbs — P4's half of the daemon.
///
/// <para><b>Verbs before tabs</b>, the rule <c>benchmark</c> was landed under and
/// the reason Phase 8 was resequenced when it turned out a button had been wired
/// to nothing. All three of these have to work over ssh on a machine with no
/// window, and the Voices tab calls exactly them rather than reaching into the
/// store itself.</para>
///
/// <para>A partial of <see cref="DaemonServer"/> rather than a service of its
/// own, because every one of them needs the same three things the rest of the
/// server needs — the live config, the engine router, and the session's idea of
/// whether it is busy — and threading those through a second object would buy
/// nothing but a constructor.</para>
/// </summary>
public sealed partial class DaemonServer
{
    /// <summary>
    /// The catalog, loaded once and kept. It is a shipped file next to the
    /// executable that cannot change without the program being replaced, so
    /// re-reading it per request would be a syscall in service of nothing —
    /// unlike <c>settings.json</c>, which a user edits while the daemon runs.
    /// </summary>
    private readonly object _catalogGate = new();
    private PiperCatalog? _catalog;
    private bool _catalogLoaded;

    /// <summary>One install/remove mutation at a time so concurrent fetches/deletes never race on one directory.</summary>
    private int _installing;

    private PiperCatalog? Catalog()
    {
        lock (_catalogGate)
        {
            if (_catalogLoaded) return _catalog;
            _catalog = PiperCatalog.TryLoad(LinuxDataPaths.BaseDir);
            _catalogLoaded = true;
            return _catalog;
        }
    }

    internal void SetCatalogForTest(PiperCatalog catalog)
    {
        lock (_catalogGate)
        {
            _catalog = catalog;
            _catalogLoaded = true;
        }
    }

    private PiperVoiceInstaller Installer() => new(_config.ModelsRoot);

    private static void WriteLocked(StreamWriter writer, object gate, Response response)
    {
        lock (gate)
        {
            try { writer.WriteLine(Protocol.Encode(response)); }
            catch (IOException) { /* the client went away mid-install */ }
            catch (ObjectDisposedException) { }
        }
    }

    // ------------------------------------------------------------------ voices

    private Response Voices()
    {
        RefreshConfig(force: false);

        var installer = Installer();
        var catalog = Catalog();
        var notes = new List<string>();

        string effectiveVoice;
        string defaultVoice;
        lock (_configGate)
        {
            effectiveVoice = EffectiveVoice;
            defaultVoice = _config.Settings.DefaultVoice;
        }

        var def = VoiceId.Parse(effectiveVoice);
        VoiceEngine defEngine;
        bool defaultInstalled;
        lock (_configGate)
        {
            defEngine = _config.ResolveEngine(effectiveVoice);
            defaultInstalled = _config.IsVoiceInstalled(effectiveVoice);
        }

        bool defaultIsPiper = defEngine == VoiceEngine.Piper && IsPiperVoice(def.Bare);

        var installed = new List<VoiceEntry>();

        var styles = SupertonicVoiceStore.InstalledStyles(_config.ModelsRoot);

        bool defaultIsStyle = defEngine == VoiceEngine.Supertonic
            && styles.Contains(def.Bare, StringComparer.OrdinalIgnoreCase);
        if (defEngine == VoiceEngine.Supertonic)
            defaultInstalled = defaultIsStyle;

        if (styles.Count > 0)
        {
            installed.Add(new VoiceEntry(
                Id: VoiceId.ForSupertonic(
                        defaultIsStyle ? def.Bare
                        : styles.FirstOrDefault(
                            st => string.Equals(st, defaultVoice, StringComparison.OrdinalIgnoreCase))
                          ?? styles[0]).ToString(),
                Engine: "supertonic",
                Name: "Supertonic",
                Installed: true,
                IsDefault: defaultIsStyle,
                Language: $"{SupertonicLanguages.All.Length} languages",
                SampleRate: 44100,
                Licence: "OpenRAIL-M",
                LicenceClass: "openrail-m",
                Speakers: styles.Count,
                SpeakerNames: styles,
                EstimatedRamMb: EngineCapabilities.Supertonic.EstimatedRamMb()));
        }
        else
        {
            notes.Add($"no voice_styles/ under {_config.ModelsRoot} — Supertonic is not installed here.");
        }

        if (!defaultInstalled && !defaultIsStyle)
        {
            notes.Add($"the configured default voice '{effectiveVoice}' is not installed — " +
                      "the next press will refuse until another is chosen.");
        }

        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            var cfg = _config.PiperVoices.Config(id);
            bool isDefault = defaultIsPiper
                && string.Equals(def.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = entry is not null
                ? catalog!.EstimatedRamMb(entry)
                : EngineCapabilities.Piper.EstimatedRamMb()
                  + (cfg?.IsPhonikud == true ? PhonikudAssets.DefaultEstimatedRamMb : 0);

            installed.Add(new VoiceEntry(
                Id: VoiceId.ForPiper(id).WithSpeaker(isDefault ? def.Speaker : null).ToString(),
                Engine: "piper",
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: entry?.Language.Code ?? cfg?.LanguageCode,
                Language: entry?.Language.Display(),
                Quality: entry?.Quality,
                SampleRate: cfg?.SampleRate ?? entry?.SampleRate,
                Bytes: installer.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "not in the catalog — installed by hand",
                LicenceClass: entry?.Licence.Class,
                LicenceUrl: entry?.Licence.Url,
                Speakers: entry?.Speakers ?? cfg?.NumSpeakers,
                SpeakerNames: entry?.SpeakerNames,
                Calibrated: _config.PiperVoices.Calibration(id) is not null,
                EstimatedRamMb: ramMb));
        }

        // Discover any installed Kokoro, Phonon, and BlueTTS voices under models/<engine>/voices/.
        AppendInstalledEngineVoices(installed, VoiceEngine.Kokoro, "kokoro", ["*.bin"], "Apache-2.0", "apache-2.0", def, defEngine);
        AppendInstalledEngineVoices(installed, VoiceEngine.Phonon, "phonon", ["*.bin", "*.json"], "Apache-2.0", "apache-2.0", def, defEngine);
        AppendInstalledEngineVoices(installed, VoiceEngine.BlueTts, "bluetts", ["*.json", "*.bin"], "MIT", "mit", def, defEngine);

        var available = new List<VoiceEntry>();
        if (catalog is null)
        {
            notes.Add($"no {PiperCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                      "nothing can be offered for download, but installed voices still work.");
        }
        else
        {
            foreach (var v in catalog.Voices)
            {
                if (installedSet.Contains(v.Id)) continue;
                available.Add(new VoiceEntry(
                    Id: v.Qualified().ToString(),
                    Engine: "piper",
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: v.Language.Code,
                    Language: v.Language.Display(),
                    Quality: v.Quality,
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, _config.ModelsRoot),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    Speakers: v.Speakers,
                    SpeakerNames: v.SpeakerNames,
                    EstimatedRamMb: catalog.EstimatedRamMb(v)));
            }
        }

        return new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                installed, available, installer.StoreRoot,
                catalog?.Source?.Revision,
                notes.Count > 0 ? notes : null),
        };
    }

    private bool IsPiperVoice(string bareId) => _config.PiperVoices.ModelPath(bareId) is not null;

    private void AppendInstalledEngineVoices(
        List<VoiceEntry> installed,
        VoiceEngine engine,
        string folder,
        string[] voicePatterns,
        string licenceName,
        string licenceClass,
        VoiceId def,
        VoiceEngine defEngine)
    {
        try
        {
            string engineDir = Path.Combine(_config.ModelsRoot, folder);
            string voicesDir = Path.Combine(engineDir, "voices");
            if (!Directory.Exists(engineDir) || !Directory.Exists(voicesDir)) return;
            if (!Directory.EnumerateFiles(engineDir, "*.onnx", SearchOption.TopDirectoryOnly).Any()) return;

            var desc = EngineCapabilities.For(engine);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = voicePatterns
                .SelectMany(p => Directory.EnumerateFiles(voicesDir, p, SearchOption.TopDirectoryOnly))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                string bare = Path.GetFileNameWithoutExtension(file);
                if (!StorePath.IsSafeVoiceId(bare) || !seen.Add(bare)) continue;
                var vid = new VoiceId(engine, bare);
                string langCode = engine switch
                {
                    VoiceEngine.Kokoro => HostConfig.KokoroLanguageForVoice(bare),
                    VoiceEngine.Phonon => "en_US",
                    VoiceEngine.BlueTts => "he_IL",
                    _ => "en_US",
                };
                string langDisplay = engine switch
                {
                    VoiceEngine.BlueTts => "Hebrew / English",
                    VoiceEngine.Phonon => "English",
                    _ => langCode,
                };
                bool isDefault = defEngine == engine
                    && string.Equals(def.Bare, bare, StringComparison.OrdinalIgnoreCase);

                installed.Add(new VoiceEntry(
                    Id: vid.ToString(),
                    Engine: desc.Key,
                    Name: bare,
                    Installed: true,
                    IsDefault: isDefault,
                    LanguageCode: langCode,
                    Language: langDisplay,
                    SampleRate: desc.DefaultSampleRate,
                    Bytes: new FileInfo(file).Length,
                    Licence: licenceName,
                    LicenceClass: licenceClass,
                    EstimatedRamMb: desc.EstimatedRamMb(_config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    // ----------------------------------------------------------------- install

    /// <summary>
    /// Download one catalog voice, reporting progress as it goes, then calibrate
    /// it in the background.
    ///
    /// <para><b>Multi-reply, like the sweep.</b> Same contract, so a client reads
    /// lines until one arrives without <see cref="Response.VoiceProgress"/> set.
    /// A 137 MB voice is minutes on a domestic link and there is nothing else the
    /// user can be told in the meantime.</para>
    /// </summary>
    private async Task VoiceInstallAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        RefreshConfig(force: false);

        if (string.IsNullOrWhiteSpace(request.Voice))
        {
            await WriteAsync(writer, Response.Fail("voice install needs a voice id"));
            return;
        }

        var wanted = VoiceId.Parse(request.Voice);
        if (!wanted.MayBePiper)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{request.Voice.Trim()}' is a {EngineCapabilities.For(wanted.Engine).DisplayName} voice, not a Piper catalog voice."));
            return;
        }

        if (Catalog() is not { } catalog)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {PiperCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no catalog to download from"));
            return;
        }

        if (catalog.Find(wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the catalog. `vst-ctl voices` lists what is."));
            return;
        }

        // Trap 7, enforced rather than documented. The daemon has no screen, so
        // what it can insist on is that the client claims to have shown one — and
        // the refusal names the terms so a script can accept them deliberately
        // rather than by discovering a flag.
        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Id} is licensed \"{voice.Licence.Name}\"" +
                (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                (voice.Licence.IsNonCommercial ? " — NON-COMMERCIAL USE ONLY" : "") +
                ". Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = Installer();

            // Progress is written from the downloader's thread, and a StreamWriter
            // is not thread-safe. One writer, one lock, and the terminal reply
            // takes the same one.
            //
            // INLINE, NOT Progress<T>. Progress<T> posts each report to the thread
            // pool (there is no SynchronizationContext here), so a report could run
            // after the terminal reply, after the client read it and hung up, and
            // after ServeAsync disposed the stream: ObjectDisposedException in a
            // pool work item ends the daemon. Inline also keeps the lines in order.
            var writeLock = new object();
            var log = new InlineProgress<string>(line =>
            {
                lock (writeLock)
                {
                    try
                    {
                        writer.WriteLine(Protocol.Encode(new Response
                        {
                            Ok = true,
                            VoiceProgress = new VoiceProgress(voice.Id, Message: line),
                        }));
                    }
                    catch (IOException) { /* the client went away; the install continues */ }
                    catch (ObjectDisposedException) { }
                }
            });

            var bytes = new InlineProgress<DownloadProgress>(p =>
            {
                lock (writeLock)
                {
                    try
                    {
                        long received = p.OverallBytesTotal > 0 ? p.OverallBytesReceived : p.BytesReceived;
                        long total = p.OverallBytesTotal > 0 ? p.OverallBytesTotal : p.BytesTotal;
                        writer.WriteLine(Protocol.Encode(new Response
                        {
                            Ok = true,
                            VoiceProgress = new VoiceProgress(
                                voice.Id, Path.GetFileName(p.Path), received, total),
                        }));
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
            });

            long downloadBytes = catalog.EstimatedDownloadBytes(voice, _config.ModelsRoot);
            Log($"voice install: {voice.Id} ({downloadBytes / (1024 * 1024)} MB, {voice.Licence.Name})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(voice, log, bytes, token, catalog);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {voice.Id} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{voice.Id} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(voice.Id, false, result.Path, result.Message),
                });
                return;
            }

            // THE STORE MUST SEE IT BEFORE ANYTHING ASKS. The download lands two
            // files INSIDE piper/<id>/, which does not change piper/'s own
            // timestamp — so a scan that ran during the download cached the set
            // without this voice and had no reason to look again.
            //
            // Invalidate both stores BEFORE reading Config(voice.Id) so the
            // reply's "calibrating" claim is made against a store that can
            // already see the newly installed voice.
            _engines?.InvalidateStores();
            _config.PiperVoices.Invalidate();
            _config.PiperVoices.Config(voice.Id);

            bool calibrating = _engines?.StartCalibration(
                voice.Id, line => Log($"calibrate: {line}")) ?? false;

            Log($"voice install: {result.Message}" + (calibrating ? "; calibrating" : ""));

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(
                    voice.Id, true, result.Path, result.Message, calibrating),
                Notice = calibrating
                    ? "measuring this voice's rate curve in the background — until it finishes, " +
                      "a requested rate is served by the uncalibrated reciprocal"
                    : null,
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    // ------------------------------------------------------------------ remove

    private Response VoiceRemove(Request request)
    {
        if (string.IsNullOrWhiteSpace(request.Voice))
            return Response.Fail("voice remove needs a voice id");

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
            return Response.Fail("a voice install is currently running — wait for it to finish first");

        bool configReloaded = false;
        Response reply;
        try
        {
            lock (_utteranceGate)
            {
                RefreshConfigLocked(force: false, out configReloaded);

                var wanted = VoiceId.Parse(request.Voice);
                if (!wanted.MayBePiper)
                {
                    return Response.Fail(
                        $"'{request.Voice.Trim()}' is a {EngineCapabilities.For(wanted.Engine).DisplayName} voice — only installed Piper voices can be removed with voice remove.");
                }

                var installer = Installer();

                if (!installer.IsInstalled(wanted.Bare))
                    return Response.Fail($"'{wanted.Bare}' is not installed");

                string effectiveVoice;
                lock (_configGate) effectiveVoice = EffectiveVoice;
                var def = VoiceId.Parse(effectiveVoice);
                if (string.Equals(def.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase) && !(request.Force ?? false))
                {
                    return Response.Fail(
                        $"'{wanted.Bare}' is the configured default voice — choose another voice first, " +
                        "or re-send with force.");
                }

                if (_engines?.IsRendering(wanted.Bare) == true
                    || _engines?.ActiveVoice is { } speaking
                    && string.Equals(speaking, wanted.Bare, StringComparison.OrdinalIgnoreCase)
                    && _session.State != SpeechState.Idle)
                {
                    return Response.Fail($"'{wanted.Bare}' is speaking right now — stop it first");
                }

                // Cancel any background calibration and unload any held session
                // BEFORE deleting files on disk so calibration cannot write into
                // a vanishing directory or keep files open during removal.
                _engines?.ForgetCalibration(wanted.Bare);
                _engines?.UnloadVoice(wanted.ToString());

                var result = installer.Remove(wanted.Bare);
                if (result.Ok)
                {
                    string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
                    OptCacheManager.PurgeOwner(cacheDir, "piper-" + wanted.Bare);
                    if (!installer.HasAnyInstalledPhonikudVoice())
                        OptCacheManager.PurgeOwner(cacheDir, PhonikudAssets.DependencyId);
                    _engines?.InvalidateStores();
                    _config.PiperVoices.Invalidate();
                    // Re-run UnloadVoice AFTER removal & store invalidation so any concurrent
                    // cold load that committed mid-remove cannot survive in EngineRegistry._slots.
                    _engines?.UnloadVoice(wanted.ToString());
                    Log($"voice remove: {result.Message}");
                }

                reply = new Response
                {
                    Ok = result.Ok,
                    Error = result.Ok ? null : result.Message,
                    Voice = new VoiceActionPayload(wanted.Bare, false, result.Path, result.Message),
                };
            }
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }

        if (configReloaded) ConfigReloaded?.Invoke();
        return reply;
    }
}

/// <summary>
/// An <see cref="IProgress{T}"/> that runs the handler on the reporting thread,
/// in order, before Report returns. See VoiceInstall for why Progress&lt;T&gt;
/// cannot be used where the handler writes to a client socket.
/// </summary>
internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
