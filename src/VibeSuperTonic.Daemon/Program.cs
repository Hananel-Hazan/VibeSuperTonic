using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Daemon.Interop;
using VibeSuperTonic.Daemon.Tray;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Linux.Audio;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;
using VibeSuperTonic.Onnx.Shared.Kokoro;
using VibeSuperTonic.Onnx.Shared.Phonon;
using VibeSuperTonic.Onnx.Shared.Piper;
using VibeSuperTonic.Piper;

// vibesupertonicd — holds the warm model for the life of the login session.
//
//   vibesupertonicd [--data <dir>] [--models <dir>] [--voice M1] [--lang en] [--preload]
//
// PORTABLE BY DEFAULT. Everything is resolved relative to the directory holding
// this executable -- models/ beside it, data/ beside it -- so the folder can be
// copied to a USB stick or another machine and resume with every setting it was
// last used with. Nothing is read from or written to $HOME. See LinuxDataPaths.
//
// Active-voice preloading runs non-blockingly on a background worker after the
// control socket is bound (disable with --no-preload), so the first hotkey press
// avoids a cold ONNX load while IdleUnloadSeconds (default 300 s) releases weights
// automatically when idle.

[assembly: SupportedOSPlatform("linux")]

// The environment variables are escape hatches, not the default. The default is
// the portable folder: a previous version defaulted models to
// ~/.local/share/vibesupertonic/models, so a portable install carrying 383 MB of
// models beside the binary would have ignored them and looked in the home
// directory instead.
string? modelsArg = Environment.GetEnvironmentVariable("VST_MODELS");
string? dataArg = Environment.GetEnvironmentVariable("VST_DATA_DIR");

string? voice = null;
string? language = null;
bool noPreload = false;

// From <VstVersion> via the csproj, not a literal. `status` reports it so a
// stale client is diagnosable, and a version that has to be edited by hand is
// one that will eventually lie — which is worse than reporting nothing.
// InformationalVersion carries "+<sha>" when a build adds source metadata;
// the part before it is the number the packers and the user talk about.
//
// Computed HERE, above the argument loop, because `--version` is answered inside
// it. build/pack-tar.sh runs all three binaries and refuses to build an archive
// whose parts disagree, so this is not merely informational — it is the guard
// against a stale binary surviving in an output folder and shipping a UI that
// disagrees with its daemon.
string version = AppVersion.Current();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--data" when i + 1 < args.Length: dataArg = args[++i]; break;
        case "--models" when i + 1 < args.Length: modelsArg = args[++i]; break;
        case "--voice" when i + 1 < args.Length: voice = args[++i]; break;
        case "--lang" when i + 1 < args.Length: language = args[++i]; break;
        case "--preload": noPreload = false; break;
        case "--no-preload": noPreload = true; break;
        case "--version":
            Console.WriteLine(version);
            return 0;
        // For AppRun and install-gpu.sh, which need the store and must not
        // re-implement the rule that picks it. One owner, asked rather than
        // copied — the same reason there is no `config set` verb.
        case "--print-store":
            Console.WriteLine(LinuxDataPaths.StoreRoot);
            return 0;
        // Called by the window at startup. The daemon does the same thing on its
        // own start; this exists so that opening the window — which is what a
        // person does when the hotkey stopped working — repairs it too.
        case "--ensure-client":
            if (LinuxDataPaths.AppImageFile is { } img)
            {
                string? said = AppImageClient.EnsureInstalled(
                    img, AppContext.BaseDirectory.TrimEnd('/'), version, LinuxDataPaths.RealHome);
                if (said is not null) Console.WriteLine(said);
            }
            return 0;
        // What a click on the tray icon would run to open the window, one word
        // per line, with the app's own variables as a leading `env K=V`. For
        // pack-snap.sh --test-install, which runs exactly this inside the
        // hotkey client's confinement; a copy of the rule there would test
        // the copy.
        case "--window-command":
            if (TrayIcon.WindowStartInfo(out string? whyNot) is not { } start)
            {
                Console.Error.WriteLine(whyNot);
                return 1;
            }
            if (SnapPeer.Current is not null
                && Environment.GetEnvironmentVariable("SNAP") is { } snapRoot
                && SnapWindow.Resolve(snapRoot, Environment.GetEnvironmentVariable, out _) is { Environment.Count: > 0 } w)
            {
                Console.WriteLine("env");
                foreach (var (key, value) in w.Environment) Console.WriteLine($"{key}={value}");
            }
            Console.WriteLine(start.FileName);
            foreach (string arg in start.ArgumentList) Console.WriteLine(arg);
            return 0;
        case "--help" or "-h":
            Console.WriteLine(
                "vibesupertonicd [--data <dir>] [--models <dir>] [--voice M1] [--lang en] [--preload|--no-preload]");
            Console.WriteLine("                [--version] [--print-store] [--window-command]");
            Console.WriteLine();
            Console.WriteLine("Portable: with no arguments, reads models/ and data/ from the");
            Console.WriteLine($"directory holding this executable ({LinuxDataPaths.BaseDir}).");
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument: {args[i]}");
            return 2;
    }
}

// Missing models are NOT a reason to refuse to start, and making them one broke
// the one path that exists to stop a hotkey being silent. On a fresh install
// vst-ctl finds no socket, starts a daemon (R-5), and waits up to 5 s for it to
// answer — so a daemon that exits 2 turns "press the key" into five seconds of
// nothing followed by "started a daemon but it did not accept a connection",
// which names neither the cause nor the fix, in a terminal the user pressing a
// hotkey is not looking at.
//
// Start anyway, answer status, and fail the speak with something actionable.
// The models are downloaded on first run of the app, never by install.sh,
// because the OpenRAIL-M acceptance has to be something a human agrees to.
// StoreRoot, not BaseDir. They are the same directory for every install that is
// not an AppImage — the tarball, a portable folder on a stick — and different
// exactly once: an AppImage's BaseDir is a read-only squashfs mount at a path
// that changes on every start, so nothing writable can be anchored to it.
string dataDir = LinuxDataPaths.ResolveDataDir(dataArg, LinuxDataPaths.StoreRoot);
string modelsRoot = string.IsNullOrWhiteSpace(modelsArg)
    ? LinuxDataPaths.DefaultModelsDir
    : Path.GetFullPath(modelsArg);

// Before anything worth logging happens, and after the data directory is known
// — which is the earliest either can be true. Everything below goes to
// data/logs/daemon.log as well as stderr, because a daemon started by a hotkey
// or a double-click has no terminal to print to and those are precisely the runs
// a user files a report about.
DaemonLog.Initialize(dataDir);

// BEFORE ANY ONNX RUNTIME CALL, and before the socket exists. If a GPU provider
// pack is installed this replaces the process with itself, with the pack's CUDA
// libraries on the loader's path — the only arrangement measured not to corrupt
// the heap at exit. Returns immediately when there is no pack, which is every
// ordinary install.
GpuProviderPack.ReexecIfNeeded(LinuxDataPaths.StoreRoot, DaemonLog.Write);

// Which vendor's pack is installed, if any — that is what "gpu" means on this
// machine. A pack that brings its own libonnxruntime.so (OpenVINO, WebGPU) is wired in
// here, still before any ONNX Runtime call. Never throws; every failure leaves
// the shipped runtime and the CPU.
GpuPack? gpuPack = GpuProviderPack.Activate(LinuxDataPaths.StoreRoot, DaemonLog.Write);
string gpuProvider = gpuPack?.Provider ?? ExecutionProviders.Cuda;

// Load whatever the last usage left in the folder, before anything can speak.
// This is the "first run picks up where it left off" half of being portable:
// with no config read, a portable install spoke with built-in defaults and
// applied no pronunciation rules at all, whatever its settings.json said.
var config = new HostConfig(dataDir, modelsRoot);
config.Reload(force: true);

if (LinuxDataPaths.AppImageFile is { } appImage)
{
    DaemonLog.Write($"appimage {appImage}, store {LinuxDataPaths.StoreRoot} " +
                    $"({LinuxDataPaths.Store.Reason})");

    // A portable home is worth naming in the log — $HOME is not where the reader
    // thinks it is, and that explains a lot of otherwise baffling paths below.
    // It is NOT a reason to remove the directory: `bind` handles this itself by
    // writing the desktop's registration to the real home, and removing a
    // portable home that holds the store is how a person loses one.
    if (LinuxDataPaths.PortableHome is { } portable)
        DaemonLog.Write(
            $"portable home in use ({portable}), so $HOME points inside it. " +
            "Hotkey binding writes the desktop's shortcut configuration to the real " +
            "home instead; everything else stays here.");

    // The hotkeys point at a copy of vst-ctl in ~/.local/bin, and upgrading is
    // replacing one file that has nothing to do with that copy. Re-checked here
    // so that every way of waking this product up also repairs the client.
    string? installed = AppImageClient.EnsureInstalled(
        appImage, AppContext.BaseDirectory.TrimEnd('/'), version, LinuxDataPaths.RealHome);
    if (installed is not null) DaemonLog.Write(installed);
}
else if (LinuxDataPaths.Sandbox is { } sandbox)
{
    // Named in the log for the same reason the AppImage is: the store is not
    // beside the binary, and every path below reads strangely until you know.
    DaemonLog.Write($"{sandbox.Kind.ToString().ToLowerInvariant()} {sandbox.Id}, " +
                    $"store {LinuxDataPaths.StoreRoot} ({LinuxDataPaths.Store.Reason})");
}

DaemonLog.Write($"data {dataDir}{(config.Writable ? "" : " (read-only)")}");
foreach (string note in config.Notes)
    DaemonLog.Write(note);

if (!config.HasAnyInstalledEngine())
{
    DaemonLog.Write(
        $"no models under {modelsRoot} — starting anyway; " +
        "speech will fail until a voice or model set is installed. " +
        "Pass --models <dir> or set VST_MODELS if they are elsewhere.");
}

var options = new DaemonOptions(voice, language, Version: version);

// HOW MANY THREADS, AND ON WHAT. Capped rather than left to ORT, which sizes its
// pool to every core and makes the desktop stutter for the length of each read.
//
// A stored measurement beats the percentage whenever it still describes this
// machine, because the percentage is a guess and this is not: the cost curve is
// not monotonic, so a share of the machine cannot be turned into the right
// thread count by arithmetic. `vst-ctl benchmark` is what writes the profile and
// `vst-ctl config` reports which of the two is in force, with its reason.
//
// This is the decision the FIRST session is built from. It is not the last word
// any more: ProviderSwitchingSynthesizer asks again before each utterance, which
// is what lets the battery rule, an edited Provider setting and a freshly
// written benchmark take effect without a restart. Until Phase 8b that was
// impossible and this comment said so — ORT does size its pool at session
// construction, and the answer turned out to be building another session rather
// than living with the first.
//
// Assigned once the session exists, which is after the synthesizer it speaks
// through — the switch asks "is anything in flight" and the answer before there
// is a session to ask is idle, which is exactly right for the startup window.
Func<SpeechStateProbe>? sessionState = null;

// Asked once, here, and remembered. The probe loads the CUDA provider library
// and reports one sentence when it cannot — the default install has no provider
// pack, so "cannot" is the ordinary answer rather than an error, and the daemon
// logs which it got because "why is my GPU idle" needs somewhere to look.
string? gpuUnavailable = OrtSynthesizer.ProbeGpu(gpuProvider);
string gpuName = ExecutionProviders.Display(gpuProvider);
DaemonLog.Write(gpuUnavailable is null
    ? $"gpu: {gpuName} provider available"
    : $"gpu: {gpuName} unavailable — {gpuUnavailable}");

// With no pack the answer above is the ordinary one, and on its own it tells a
// person nothing about what to do. The detected hardware turns it into the
// installer to run. A HINT, never a gate: it only extends the sentence, and the
// CPU path does not depend on it.
if (gpuPack is null && gpuUnavailable is not null
    && GpuPacks.InstallHint(GpuPacks.DetectVendorIds(), installed: null) is { } gpuHint)
{
    gpuUnavailable = $"{gpuUnavailable} — {gpuHint}";
    DaemonLog.Write($"gpu: {gpuHint}");
}

var startupVoice = config.BenchmarkVoiceFor(voice);
var machineNow = MachineFacts.Current(modelsRoot, config.TotalStepFor(startupVoice),
    startupVoice, language ?? config.Settings.Language,
    engine: EngineCapabilities.Supertonic.Key,
    precision: EngineCapabilities.Supertonic.DefaultPrecision);
var storedProfile = BenchmarkStore.LoadFor(LinuxDataPaths.BenchmarkFile(dataDir), machineNow);
var startupDecision = ExecutionDecision.Decide(
    storedProfile,
    machineNow,
    config.Settings.MaxCpuPercent,
    Environment.ProcessorCount,
    config.Settings.Provider,
    gpuUnavailable,
    machineNow.PowerState,
    config.Settings.GpuOnBattery,
    gpuProvider);

DaemonLog.Write($"version {version}, inference {startupDecision.Describe()} " +
                $"of {Environment.ProcessorCount} logical processors, power {machineNow.PowerState}");

// IS THIS INSTALL WHERE IT WAS LAST TIME? One small file read and eight string
// comparisons on the ordinary start, which is the only cost that matters: this
// daemon is frequently started BY a hotkey press and R-5 says a press must never
// be silent, so nothing here may probe, block or repair. When something HAS
// moved it says so precisely and names the script that fixes it — the hotkeys
// and the desktop entry live in the desktop's own configuration, and this
// project has already learned what happens when this program writes those
// itself. The UI reads the result through `config` and puts it in a banner.
var startupTarget = config.ResolveBenchmarkTarget(voice, language);
var installMachineNow = startupTarget is not null
    ? MachineFacts.Current(modelsRoot, startupTarget.TotalStep, startupTarget.VoiceId, startupTarget.Language,
        engine: EngineCapabilities.KeyFor(startupTarget.Engine),
        precision: startupTarget.Precision)
    : machineNow;
var installProfile = startupTarget is not null
    ? BenchmarkStore.LoadFor(LinuxDataPaths.BenchmarkFile(dataDir), installMachineNow)
    : null;
var installCheck = InstallWatch.Run(dataDir, modelsRoot, version, installProfile, installMachineNow);
foreach (var change in installCheck.Changes) DaemonLog.Write($"install: {change.What}");
foreach (string program in installCheck.BrokenLaunchers)
    DaemonLog.Write($"install: a desktop shortcut runs {program}, which is not there");

string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
long MaxOptCacheBytes() => Math.Clamp(config.Settings.MaxOptCacheMb, 0, KnobRanges.MaxOptCacheMbMax) * 1024L * 1024L;

// The factory the benchmark verb sweeps with, and the one the provider switch
// rebuilds through — the same constructor the daemon's own session uses, so a
// row measures what the daemon would actually get.
Func<int, string, ISynthesizer> synthesizerFor =
    (threads, provider) => new OrtSynthesizer(
        modelsRoot, provider, intraOpThreads: threads,
        // Read from the config as it is NOW, not captured: ProviderSwitchingSynthesizer
        // rebuilds between utterances when this changes, and a captured value
        // would rebuild into the same number forever.
        interOpThreads: CpuBudget.InterOpThreads(config.Settings.OnnxInterOpThreads),
        optCacheDir: optCacheDir,
        maxOptCacheBytes: MaxOptCacheBytes());

// Run the daemon body inside a dedicated async local function so EVERY `using`
// resource (server, session, audio sink, tray/MPRIS/shortcuts, EngineRegistry +
// drained background disposals, phonemizers, and ProviderSwitchingSynthesizer)
// completes deterministic Dispose() BEFORE we return or invoke _exit().
string? pendingRestartAppImage = null;
int finalExitCode = await RunDaemonAsync();
DaemonLog.Write("stopped");
if (pendingRestartAppImage is { Length: > 0 } restartImage && File.Exists(restartImage))
{
    try
    {
        var relaunch = new ProcessStartInfo(restartImage)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        relaunch.ArgumentList.Add("daemon");
        Process.Start(relaunch);
        DaemonLog.Write($"update: relaunched updated daemon from {restartImage}");
    }
    catch (Exception ex)
    {
        DaemonLog.Write($"update: could not relaunch {restartImage}: {ex.Message}");
    }
}
if (gpuUnavailable is null)
    GpuProviderPack.ExitCleanAfterTeardown(finalExitCode);
return finalExitCode;

async Task<int> RunDaemonAsync()
{
// The session speaks through the switch, not through a fixed backend: the
// battery rule, an edited Provider setting and a freshly written benchmark all
// take effect on the next utterance rather than the next daemon start. It owns
// the inner synthesizer's lifetime, which is why only this one is `using`.
ProviderSwitchingSynthesizer? switcher = null;
using ISynthesizer synth = switcher = new ProviderSwitchingSynthesizer(
    config,
    startupDecision,
    synthesizerFor(startupDecision.Threads, startupDecision.Provider),
    synthesizerFor,
    gpuUnavailable,
    () => sessionState?.Invoke() ?? SpeechStateProbe.Idle,
    DaemonLog.Write,
    voice,
    language,
    gpuProvider);

// ------------------------------------------------------------------ Piper
//
// The second engine. Which voice speaks decides which engine renders — a voice
// belongs to exactly one of them, so an Engine setting that could disagree with
// the voice is a setting that eventually would.
//
// PROBED AT STARTUP AND LOGGED, because the difference between our espeak-ng and
// a distro one is inaudible right up until it is a report about prosody:
// espeak_TextToPhonemesWithTerminator does not exist at the 1.52.0 TAG, and
// without it every input collapses to one sentence and the trailing punctuation
// the models were trained on is missing. Whether a distro package has it is a
// separate question the version string does not answer — Ubuntu 26.04's 1.52.0
// package DOES export it, Debian 12's 1.51 does not — so the phonemizer asks the
// library it bound rather than reasoning from the version. See EspeakLibrary.
var espeak = EspeakLibrary.Probe();
DaemonLog.Write(config.PiperVoices.Voices.Count > 0 || espeak.Path is not null
    ? espeak.Describe()
    : $"piper: no voices in {config.PiperVoices.Root}");

// Built on first use rather than at startup: it loads dictionaries and
// initialises process-global state in a native library, and an install with no
// Piper voices should pay none of that. One per process — espeak_Initialize is
// global and a second one with a different data directory silently rebinds the
// first.
var phonemizer = new Lazy<EspeakPhonemizer>(
    () => new EspeakPhonemizer(espeak), LazyThreadSafetyMode.ExecutionAndPublication);

// Per-engine execution policy coordinator: resolves provider + intra-op threads
// independently per engine so GPU-eligible engines (Kokoro FP32, Piper, BlueTTS) use
// the installed GPU pack with automatic CPU fallback while CPU-only engines (Phonon,
// Kokoro INT8, Phonikud, RenikudPlus) never inherit Supertonic's tiny GPU thread count.
var executionCoordinator = new EngineExecutionCoordinator(
    config,
    switcher,
    gpuProvider,
    gpuUnavailable,
    DaemonLog.Write,
    voice,
    language);

// Pure-C# Phonikud Hebrew diacritizer + IPA phonemizer. Construction performs
// zero disk I/O and loads zero weights; the ~294 MB INT8 ONNX model loads lazily
// on the first Phonikud voice utterance (or active-voice preload) and unloads cleanly
// under LRU/idle sweeps. Stays on CPU (empirically faster than CUDA with 0 VRAM).
// Declared before `engines` so `engines.Dispose()` drains Piper synthesizers first.
using var phonikudPhonemizer = PhonikudPhonemizer.FromModelsRoot(
    modelsRoot,
    ExecutionProviders.Cpu,
    intraOpThreads: executionCoordinator.AuxiliaryCpuThreads,
    interOpThreads: CpuBudget.InterOpThreads(config.Settings.OnnxInterOpThreads),
    optCacheDir: optCacheDir,
    maxOptCacheBytes: MaxOptCacheBytes());

// BlueTTS V3 phonemizers (zero eager startup cost: neither opens libpolyg2p.so,
// polyg2p_data, nor RenikudPlus model_int8.onnx until a BlueTTS utterance arrives).
// RenikudPlus stays on CPU (empirically faster than CUDA with 0 VRAM).
// Declared before `engines` so `engines.Dispose()` drains BlueTTS synthesizers first.
using var blueTtsPolyg2p = new LazyPolyg2pPhonemizer(modelsRoot, LinuxDataPaths.BaseDir);
using var blueTtsRenikud = RenikudPlusPhonemizer.FromModelsRoot(
    modelsRoot,
    ExecutionProviders.Cpu,
    intraOpThreads: executionCoordinator.AuxiliaryCpuThreads,
    interOpThreads: CpuBudget.InterOpThreads(config.Settings.OnnxInterOpThreads),
    optCacheDir: optCacheDir,
    maxOptCacheBytes: MaxOptCacheBytes());

using var engines = new EngineRegistry(
    synth,
    config.PiperVoices,
    modelPath => executionCoordinator.BuildWithFallback(
        VoiceEngine.Piper,
        EngineCapabilities.PrecisionFp32,
        (prov, intra, inter) => new PiperSynthesizer(
            modelPath,
            cfg => cfg.IsPhonikud ? (IPhonemizer)phonikudPhonemizer : phonemizer.Value,
            prov,
            intraOpThreads: intra,
            interOpThreads: inter,
            optCacheDir: optCacheDir,
            cacheOwnerTag: "piper-" + Path.GetFileNameWithoutExtension(modelPath),
            maxOptCacheBytes: MaxOptCacheBytes())),
    () => sessionState?.Invoke() ?? SpeechStateProbe.Idle,
    DaemonLog.Write,
    maxResidentModelMb: () => config.Settings.MaxResidentModelMb,
    idleUnloadSeconds: () => config.Settings.IdleUnloadSeconds,
    precisionForVoice: v => config.PrecisionFor(v),
    supertonicSwitcher: switcher,
    isPhonikudResident: () => phonikudPhonemizer.IsLoaded,
    tryUnloadPhonikudGuarded: canUnload => phonikudPhonemizer.TryUnloadWhenIdle(canUnload),
    phonikudRamMb: () => phonikudPhonemizer.ResidentRamMb,
    resolvePiperExecution: p => executionCoordinator.Decide(VoiceEngine.Piper, p),
    resolvePiperInterOp: () => executionCoordinator.InterOpThreads,
    resolveWarmupSteps: (eng, bare) => config.BuildStartupWarmupSteps(eng, bare, voice, language),
    buildSupertonicForBenchmark: synthesizerFor,
    buildPiperForBenchmark: (modelPath, prov, intra, inter) => new PiperSynthesizer(
        modelPath,
        cfg => cfg.IsPhonikud ? (IPhonemizer)phonikudPhonemizer : phonemizer.Value,
        prov,
        intraOpThreads: intra,
        interOpThreads: inter,
        optCacheDir: optCacheDir,
        cacheOwnerTag: "piper-" + Path.GetFileNameWithoutExtension(modelPath),
        maxOptCacheBytes: MaxOptCacheBytes()));

// ------------------------------------------------------------ Kokoro & Phonon
//
// Zero eager startup cost: neither provider opens ONNX weights, lexicons, or
// espeak-ng until a Kokoro or Phonon voice is actually requested (or preloaded).
var kokoroEspeak = new Lazy<KokoroEspeakPhonemizer>(
    () => new KokoroEspeakPhonemizer(phonemizer.Value),
    LazyThreadSafetyMode.ExecutionAndPublication);
var kokoroPhonemizer = new KokoroCompositePhonemizer(
    config.KokoroVoices.LexiconsRoot,
    new LazyKokoroEspeakAdapter(kokoroEspeak));

engines.RegisterProvider(new KokoroEngineProvider(
    config.KokoroVoices,
    (modelPath, precision) => executionCoordinator.BuildWithFallback(
        VoiceEngine.Kokoro,
        precision,
        (prov, intra, inter) => new KokoroSynthesizer(
            modelPath,
            config.KokoroVoices.VoicesRoot,
            kokoroPhonemizer,
            precision: precision,
            provider: prov,
            intraOpThreads: intra,
            interOpThreads: inter,
            optCacheDir: optCacheDir,
            maxOptCacheBytes: MaxOptCacheBytes())),
    resolveExecution: p => executionCoordinator.Decide(VoiceEngine.Kokoro, p),
    resolveInterOp: () => executionCoordinator.InterOpThreads,
    buildKokoroForBenchmark: (modelPath, precision, prov, intra, inter) => new KokoroSynthesizer(
        modelPath,
        config.KokoroVoices.VoicesRoot,
        kokoroPhonemizer,
        precision: precision,
        provider: prov,
        intraOpThreads: intra,
        interOpThreads: inter,
        optCacheDir: optCacheDir,
        maxOptCacheBytes: MaxOptCacheBytes())));

engines.RegisterProvider(new PhononEngineProvider(
    config.PhononVoices,
    paths => executionCoordinator.BuildWithFallback(
        VoiceEngine.Phonon,
        paths.Precision,
        (prov, intra, inter) => new PhononSynthesizer(
            paths,
            provider: prov,
            intraOpThreads: intra,
            interOpThreads: inter,
            maxOptCacheBytes: MaxOptCacheBytes())),
    resolveExecution: p => executionCoordinator.Decide(VoiceEngine.Phonon, p),
    resolveInterOp: () => executionCoordinator.InterOpThreads,
    buildPhononForBenchmark: (paths, prov, intra, inter) => new PhononSynthesizer(
        paths,
        provider: prov,
        intraOpThreads: intra,
        interOpThreads: inter,
        maxOptCacheBytes: MaxOptCacheBytes())));

engines.RegisterProvider(new BlueTtsEngineProvider(
    config.BlueTtsVoices,
    precision => executionCoordinator.BuildWithFallback(
        VoiceEngine.BlueTts,
        precision,
        (prov, intra, inter) => BlueTtsSynthesizer.FromModelsRoot(
            modelsRoot,
            blueTtsPolyg2p,
            blueTtsRenikud,
            precision: precision,
            provider: prov,
            intraOpThreads: intra,
            interOpThreads: inter,
            optCacheDir: optCacheDir,
            maxOptCacheBytes: MaxOptCacheBytes())),
    renikud: blueTtsRenikud,
    onStoreInvalidated: blueTtsPolyg2p.Invalidate,
    resolveExecution: p => executionCoordinator.Decide(VoiceEngine.BlueTts, p),
    resolveInterOp: () => executionCoordinator.InterOpThreads,
    buildBlueTtsForBenchmark: (precision, prov, intra, inter) => BlueTtsSynthesizer.FromModelsRoot(
        modelsRoot,
        blueTtsPolyg2p,
        blueTtsRenikud,
        precision: precision,
        provider: prov,
        intraOpThreads: intra,
        interOpThreads: inter,
        optCacheDir: optCacheDir,
        maxOptCacheBytes: MaxOptCacheBytes())));

{
    string activeStartupVoice = EngineRegistry.StartupVoice(voice, config);
    VoiceEngine activeStartupEngine = config.ResolveEngine(activeStartupVoice);
    if (activeStartupEngine != VoiceEngine.Supertonic)
    {
        string requestedPrecision = config.PrecisionFor(activeStartupVoice);
        string resolvedPrecision = activeStartupEngine switch
        {
            VoiceEngine.Kokoro => config.KokoroVoices.ResolvePrecision(requestedPrecision),
            VoiceEngine.Phonon => config.PhononVoices.ResolveEffectivePrecision(requestedPrecision) ?? requestedPrecision,
            VoiceEngine.BlueTts => config.BlueTtsVoices.ResolveEffectivePrecision(requestedPrecision) ?? requestedPrecision,
            _ => requestedPrecision,
        };
        var (activeDecision, _) = engines.ResolveExecutionFor(activeStartupEngine, requestedPrecision);
        activeDecision ??= executionCoordinator.Decide(activeStartupEngine, resolvedPrecision);
        DaemonLog.Write(
            $"active engine {EngineCapabilities.KeyFor(activeStartupEngine)} ({resolvedPrecision}): " +
            $"{activeDecision.Describe()}, aux CPU {executionCoordinator.AuxiliaryCpuThreads} threads");
    }
}

// Opened on the first request that needs to play, not here. Opening here meant a
// machine whose audio server was unreachable got an unhandled exception and a
// core dump before the control socket existed -- so every verb that could have
// explained it was gone too, and with vst-ctl's autostart (R-5) that is a hotkey
// that silently does nothing. Same failure shape as the missing model set, and
// the same fix: start anyway, and let the speak path say what is wrong.
// 44100 is Supertonic's rate and therefore the daemon's starting one; a Piper
// voice re-tunes it between utterances, because nothing here resamples.
using var sink = new LazyAudioSink(
    TimeStretch.SupertonicSampleRate,
    rate => new PulseAudioSink(rate, "VibeSuperTonic"));
// The session speaks through the ENGINE ROUTER, which speaks through the
// provider switch when the voice is Supertonic's. Three layers, each of which
// may only change between utterances, and each of which the session is unaware
// of by design: it holds one ISynthesizer for the life of the daemon.
// Measured at the one place every engine's render passes, so the diagnostics verb
// reports Piper and Supertonic alike. See DiagnosticSynthesizer.
var diagnostics = new DiagnosticsTracker();
var session = new SpeechSession(new DiagnosticSynthesizer(engines, diagnostics), sink, config.SessionOptions);
sessionState = () => session.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;
// ClipboardFallback is read once here rather than per capture: a reload can
// change it, but the selection source is built with the daemon, and a hotkey
// that changes behaviour halfway through a session is worse than one that needs
// a restart to pick the setting up. Noted in the setting's own documentation.
//
// WHICH SOURCE. On a Wayland session the X11 source is nearly blind: a native
// Wayland client's selection never reaches X11 PRIMARY, and on the machine this
// was written against exactly one running application was an X11 client — so
// `read` answered "nothing is selected" for everything the user actually uses.
// The Wayland source is a strict superset there, because KWin bridges XWayland
// clients' selections into Wayland and this reads both.
//
// Decided by asking the compositor rather than by trusting $XDG_SESSION_TYPE:
// the variable is set by the session manager and a daemon started from cron, a
// service or an ssh login may not have inherited it, while a connection either
// succeeds or does not. VST_SELECTION forces the answer for diagnosis.
//
// Unlike the X11 source there is no per-request display to thread through here.
// $DISPLAY had to arrive with the request because a daemon can legitimately be
// started with the wrong one; the Wayland equivalent is $XDG_RUNTIME_DIR, and
// this daemon's control socket already lives there — so a daemon vst-ctl can
// reach at all is one whose runtime dir is right by construction.
string? forced = Environment.GetEnvironmentVariable("VST_SELECTION");
// In a snap the socket the probe looks for may not be linked in yet. See the type.
if (SnapPeer.Current is not null
    && SnapWaylandLink.Ensure(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
        Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) is { } linked)
    DaemonLog.Write(linked);
bool useWayland = forced switch
{
    "wayland" => true,
    "x11" => false,
    _ => WaylandNative.CanConnect(),
};
// AutoCopy presses Ctrl+C through the desktop's RemoteDesktop portal (supported
// unsandboxed as well as inside Snap and Flatpak). Read once, like ClipboardFallback.
PortalCopyKey? portalCopyKey = useWayland && config.Settings.AutoCopy
    ? new PortalCopyKey(config.DataDir, DaemonLog.Write)
    : null;
portalCopyKey?.TryWarmSavedSession();
ICopyKey? copyKey = portalCopyKey;
using IDisposable? copyKeyDisposable = copyKey as IDisposable;
IClipboardRestorer? clipboardRestorer = copyKey is not null
    ? new WlCopyClipboardRestorer(DaemonLog.Write)
    : null;
DaemonServer? serverRef = null;
ISelectionSource selectionSource = useWayland
    ? new WaylandSelectionSource(
        config.Settings.ClipboardFallback,
        copyKey,
        () => serverRef?.UiFocused ?? false,
        clipboardRestorer)
    : new X11SelectionSource(
        config.Settings.ClipboardFallback,
        pid => serverRef?.IsOwnUiPid(pid) ?? false);
DaemonLog.Write($"selection source: {(useWayland ? "wayland (ext-data-control-v1)" : "x11 (PRIMARY)")}"
    + (copyKey is null ? "" : ", AutoCopy on")
    + (forced is null ? "" : $", forced by VST_SELECTION={forced}"));

using var server = serverRef = new DaemonServer(
    options, config, engines, session,
    selectionSource, sink,
    synthesizerFor, switcher, engines, installCheck, diagnostics,
    auxiliaryCpuThreads: () => executionCoordinator.AuxiliaryCpuThreads);

using var earconGate = new SemaphoreSlim(1, 1);
server.EarconPlayer = kind => _ = Task.Run(() =>
{
    bool entered = false;
    try
    {
        entered = earconGate.Wait(0);
        if (!entered) return;
        short[] pcm = Earcons.Generate(kind, 22050);
        using var cueSink = new PulseAudioSink(22050, "VibeSuperTonic Cue");
        cueSink.Write(pcm);
        cueSink.Drain();
    }
    catch
    {
        // Audio cues are purely optional; never surface cue errors or shutdown races.
    }
    finally
    {
        if (entered)
            try { earconGate.Release(); } catch (ObjectDisposedException) { }
    }
});

// BEFORE the tray and before --preload. A daemon that has lost the race for the
// socket must not register a tray icon on its way out, and a preloading daemon
// must be answering while it loads: vst-ctl waits five seconds for an autostarted
// daemon to accept a connection, and a model set takes longer than that to read.
try
{
    server.Bind();
}
catch (IOException ex)
{
    DaemonLog.Write(ex.Message);
    return 1;
}
catch (UnauthorizedAccessException ex)
{
    // Bind turns the /tmp fallback's "directory belongs to someone else" into an
    // IOException already; this is the belt for any path it does not cover. An
    // unhandled exception here is exit 134 and a core file with no log line.
    DaemonLog.Write($"cannot use the control socket's directory: {ex.Message}");
    return 1;
}

// Pointed at the configured voice's engine at startup rather than at the first
// press: the log says which engine a daemon is holding before anyone asks it to
// speak, and a Piper voice that has never been calibrated starts being measured
// now instead of during the first utterance the user is waiting on.
//
// AFTER Bind and on a worker, because building a Piper session takes time and
// the socket must already be answering (vst-ctl's autostart waits five seconds).
// SelectAtStartup never loads Supertonic: see it for the 380 MB that used to
// load here, before the socket existed, on every start. --preload below waits
// for this, so it preloads the engine that was selected.
// Caught here: the --preload await below would otherwise rethrow a failure of
// the store scan (an unreadable models folder) and end the daemon at startup.
var startupSelection = Task.Run(() => server.RunStartupSelection());

using var lifetime = new CancellationTokenSource();

// Every way this process is asked to stop has to stop the *speech* too: a
// daemon that exits mid-utterance leaves libpulse holding a buffer that keeps
// playing after the process is gone.
//
// SIGHUP is in the list because the daemon is often started from a shell that
// then exits, and the default action for SIGHUP is to terminate — which killed
// it mid-utterance with no cleanup and no log line during development.
//
// Deliberately NO ProcessExit handler. It runs after Main has returned and
// disposed everything, so cancelling from it throws ObjectDisposedException on
// a thread with no handler — the process then core-dumps *after* a clean
// shutdown. Exit code 134 and a core file is what systemd and anyone reading
// journald would call a crash, and a restart policy would act on it.
var signals = new List<PosixSignalRegistration>();
foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
{
    signals.Add(PosixSignalRegistration.Create(signal, ctx =>
    {
        ctx.Cancel = true;      // we are handling it; do not take the default action
        lifetime.Cancel();
    }));
}

// The tray. Built after the server because it is a client of it — its menu rows
// call the same verbs vst-ctl does — and started before the accept loop so the
// icon is there by the time anything can ask about it.
//
// It is handed a subscription and an invoker, never the session: R-1's hazard is
// tray code reading pipeline state directly because it happens to be in the same
// process, and the cheapest defence is not giving it the reference.
//
// StartAsync never throws. A tray that cannot be built is a cosmetic loss; a
// daemon that refuses to start is a hotkey that silently does nothing, and that
// trade is the whole reason `status` carries a Tray field.
using var tray = new TrayIcon(
    server.Invoke, () => server.UiAttached, DaemonLog.Write, server.RaiseWindow,
    () => server.ClientDisplay.ForWindow(File.Exists),
    server.ApplyUpdate,
    server.ApplyGitHubUpdate);
server.TrayStatus = () => tray.Status;
server.UpdatePending += tray.OnUpdatePending;
server.GitHubUpdateAvailable += tray.OnGitHubUpdateAvailable;
session.Emitted += tray.OnSessionEvent;
server.UiAttachedChanged += tray.OnUiAttachedChanged;

var updateService = new AppUpdateService(
    dataDir: dataDir,
    modelsRoot: modelsRoot,
    currentVersion: version,
    getOptions: () => config.Settings.Updates ?? new UpdateOptions(),
    isGpuHealthy: () => executionCoordinator.IsGpuHealthy,
    getConfiguredProvider: () => config.Settings.Provider,
    isBusy: () => server.IsBusyForUpdate,
    log: DaemonLog.Write,
    triggerRestart: server.ScheduleAppImageRestart);
server.UpdateService = updateService;
_ = Task.Run(() =>
{
    try { updateService.RunStartupHygieneIfNeeded(installCheck); }
    catch (Exception ex) { DaemonLog.Write($"hygiene: startup check failed: {ex.Message}"); }
});

// MPRIS2 media-player controls for headphones and desktop media widgets.
// Active-only bus-name lifecycle: claims org.mpris.MediaPlayer2.vibesupertonic
// (or .io.github.hananel_hazan.VibeSuperTonic in Flatpak) only while speaking/paused.
using var mpris = new MprisController(
    server.Invoke,
    tray.OpenWindow,
    () => config.Settings.MprisEnabled,
    () => config.Settings.MprisShowTextSnippet,
    () => server.CurrentRateScale,
    DaemonLog.Write);
session.Emitted += mpris.OnSessionEvent;
server.ConfigReloaded += mpris.OnConfigChanged;

// GlobalShortcuts portal (v1/v2) + background autostart (Background portal / XDG .desktop).
var background = new PortalBackground(DaemonLog.Write, dataDir: dataDir);
using var shortcuts = new PortalShortcuts(
    server.Invoke,
    () => config.Settings.ShortcutsMode,
    background,
    DaemonLog.Write);
server.ShortcutsStatus = shortcuts.Snapshot;
server.ShortcutsConfigureHandler = shortcuts.ConfigureAsync;
server.ConfigReloaded += shortcuts.OnConfigChanged;

int exitCode = 0;
Task backgroundPreload = Task.CompletedTask;
try
{
    // Warm the active configured voice on a background worker AFTER the control
    // socket is bound and while RunAsync is already accepting connections, so the
    // first hotkey press does not pay a cold ONNX load and vst-ctl never blocks.
    // Idle unload (IdleUnloadSeconds, default 300 s) automatically releases the
    // weights again if the user stays idle.
    if (!noPreload)
    {
        backgroundPreload = Task.Run(async () =>
        {
            try
            {
                await startupSelection.ConfigureAwait(false);
                if (!lifetime.IsCancellationRequested)
                    await server.PreloadActiveIfInstalledAsync(lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DaemonLog.Write($"preload failed: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    await RunServerWithBackgroundDesktopAsync(
        server,
        lifetime.Token,
        DaemonLog.Write,
        ct => tray.StartAsync(ct),
        ct => mpris.StartAsync(ct),
        ct => shortcuts.StartAsync(ct));
}
catch (IOException ex)
{
    DaemonLog.Write(ex.Message);
    exitCode = 1;
}
finally
{
    // Cancel lifetime FIRST so `vst-ctl shutdown` (which only cancels DaemonServer's
    // internal linked token) immediately aborts any in-flight startup preload / GPU
    // warmup via RunOptions.Terminate instead of running to completion during shutdown.
    try { lifetime.Cancel(); } catch { /* already cancelled */ }

    session.Stop();
    try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* going away */ }
    // A Piper build or active-voice preload still running must not outlive the router it is building into.
    try { await startupSelection.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* going away */ }
    try { await backgroundPreload.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* going away */ }

    // Unsubscribe before TrayIcon/MprisController/PortalShortcuts using-scopes dispose ahead of DaemonServer (#164).
    server.ConfigReloaded -= shortcuts.OnConfigChanged;
    server.ShortcutsStatus = null;
    server.ShortcutsConfigureHandler = null;
    server.ConfigReloaded -= mpris.OnConfigChanged;
    session.Emitted -= mpris.OnSessionEvent;
    server.UpdatePending -= tray.OnUpdatePending;
    server.GitHubUpdateAvailable -= tray.OnGitHubUpdateAvailable;
    session.Emitted -= tray.OnSessionEvent;
    server.UiAttachedChanged -= tray.OnUiAttachedChanged;
    server.TrayStatus = null;
    pendingRestartAppImage = server.PendingRestartAppImage;

    foreach (var registration in signals) registration.Dispose();

    switcher?.FlushUsage();
    executionCoordinator.FlushUsage();
}

return exitCode;
}

internal partial class Program
{
    internal static Task RunServerWithBackgroundDesktopAsync(
        DaemonServer server,
        CancellationToken lifetimeToken,
        params Func<CancellationToken, Task>[] desktopStarters) =>
        RunServerWithBackgroundDesktopAsync(server, lifetimeToken, DaemonLog.Write, desktopStarters);

    internal static async Task RunServerWithBackgroundDesktopAsync(
        DaemonServer server,
        CancellationToken lifetimeToken,
        Action<string>? log,
        params Func<CancellationToken, Task>[] desktopStarters)
    {
        using var desktopCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        var runTask = server.RunAsync(lifetimeToken);

        Task desktopTask = desktopStarters.Length == 0
            ? Task.CompletedTask
            : Task.WhenAll(desktopStarters.Select(starter => Task.Run(async () =>
            {
                try
                {
                    await starter(desktopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (desktopCts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    log?.Invoke($"desktop startup failed: {ex.GetType().Name}: {ex.Message}");
                }
            })));

        try
        {
            await runTask.ConfigureAwait(false);
        }
        finally
        {
            try { desktopCts.Cancel(); } catch { /* already cancelled */ }
            try { await desktopTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { /* going away */ }
        }
    }
}

/// <summary>
/// Defers <see cref="EspeakPhonemizer"/> initialisation until a non-CJK espeak-backed
/// Kokoro voice actually phonemises text, keeping daemon startup cost at zero.
/// </summary>
file sealed class LazyKokoroEspeakAdapter(Lazy<KokoroEspeakPhonemizer> inner) : IKokoroPhonemizer
{
    public bool SupportsLanguage(string kokoroLanguage) =>
        KokoroVocab.EspeakVoiceFor(kokoroLanguage) is not null;

    public KokoroPhonemization Phonemize(
        string text, string kokoroLanguage, CancellationToken cancellationToken = default) =>
        inner.Value.Phonemize(text, kokoroLanguage, cancellationToken);
}
