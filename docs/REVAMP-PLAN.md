# VibeSuperTonic — Codebase Audit & Full Revamp Plan

Written 2026-12-30 after a full-repository, line-by-line audit across all four codebases (`Core`/`Onnx.Shared`/`Onnx.Ort`/`Piper`, Linux `Daemon`/`Ctl`/`SpeechD`/`Linux.Audio`, Linux `Ui`/`Ui.Tests`, Windows `Engine`/`Launcher`/`RenderHost`, and `build/`/`.github/`).

**Why this plan exists.** VibeSuperTonic grew rapidly from a single-engine Supertonic wrapper into a 5-engine TTS platform (Supertonic, Piper, Kokoro, Phonon, BlueTTS) spanning Linux and Windows, with Supertonic now optional and removable. That growth left behind five structural problems:

1. **Supertonic-first coupling everywhere** — dozens of silent fallbacks to `"supertonic"` / `"M1"` / `models/onnx` / 44.1 kHz / `TotalStep`, plus a dual-track runtime where Supertonic lives outside `EngineRegistry._slots` (Linux) and `WindowsEngineManager._slots` (Windows).
2. **20+ copy-pasted per-engine switch ladders & 6 parallel voice scanners** — adding or updating one engine requires coordinated edits across 20+ files on Linux and Windows plus 9+ build/packaging/CI scripts.
3. **God-classes & missing state boundaries** — `DaemonServer` (5,238 LOC), `EngineRegistry` (3,171 LOC), `TuneTab` (1,719 LOC), `HostConfig` (1,666 LOC), `WindowsEngineManager` (1,579 LOC), `VoicesTab` (1,499 LOC), `Ctl/Program.cs` (1,348 LOC), `SpeechdModule` (1,220 LOC), `ProviderSwitchingSynthesizer` (1,170 LOC).
4. **Hot-path latency, memory, and I/O inefficiencies** — per-decision recursive `ModelSet.Fingerprint` + `/sys/class/power_supply` walks, O(N) VoiceStore `stat` scans on every lookup, 4× ORT thread pools with spinning threads, per-step native `RunOptions`/`OrtValue` churn, LOH base64 audio chunks (~500 KB/0.74 s), per-utterance `vst-ctl` subprocesses in `vst-speechd`, synchronous UI-thread socket/file I/O, and 32-bit x86 VA eviction/pinning hazards on Windows.
5. **Layout clipping & test blind spots** — 31 non-wrapping horizontal `StackPanel`s and 0 star-sized `Grid`s in Linux UI (causing clipping such as `VoicesTab` `Remove` off-screen at 900 px and high-DPI overflows), fixed-height WinForms clipping + undisposed `ToolTip`/`Font` handles, and almost no geometry or Supertonic-absent E2E test coverage.

> **Already fixed in 0.4.0 (prior to executing this plan):**
> - Linux `ExportTab` 2-row layout, independent `ffmpeg` detection, and in-flight wait (`22bd7a0`).
> - Linux multi-engine benchmark support across Supertonic, BlueTTS, Kokoro, Phonon, and Piper without requiring `models/onnx`, GPU eligibility filtering per engine/precision, per-engine `EngineExecutionPolicy` benchmark application, native-script benchmark samples, live `InstallBanner` staleness clearing & grammar fix, and human-readable `StatusTab` benchmark formatting.

---

## 1. Non-Negotiable Invariants (Must Hold at Every Phase)

Every refactor phase must preserve these constraints without exception:

| Invariant | What must stay true |
|---|---|
| **`VibeSuperTonic.Core` purity** | `net10.0`, `<VstPortable>true</VstPortable>` (`CA1416` error), **zero NuGet `PackageReference`**, **no `InternalsVisibleTo`**, NativeAOT-clean (source-gen JSON, zero reflection). |
| **`VibeSuperTonic.Onnx.Shared` boundary** | Compiled into both Linux (`Onnx.Ort`) and Windows (`Engine` with `#if ORT_DIRECTML`); **zero reference to `VibeSuperTonic.Piper` / `espeak-ng`** so the Windows ZIP stays 100% MIT + Apache-2.0 (zero GPL). |
| **ORT `1.22.1` pin** | Retained until Microsoft restores `win-x86/native/onnxruntime.dll` (CI assertion in `.github/workflows/build.yml:97-106`). `Directory.Build.targets` continues stripping 330 MB `libonnxruntime_providers_{cuda,tensorrt}` from Linux defaults. |
| **NativeAOT CLI & SpeechD budgets** | `vst-ctl` < 10 ms startup, zero ORT, `InvariantGlobalization=true`; `vst-speechd` zero `libspeechd_module`/audio/ICU deps and zero daemon boot on `LIST VOICES`. |
| **Licensing & zero bundled models** | MIT source; GPL-3.0-or-later Linux archive; zero-GPL Windows ZIP; all models downloaded on demand with explicit per-licence consent and SHA-256 verification. |
| **Sandbox confinement** | Strict Snap confinement (bare `vst-ctl`, no `command-chain`, no `personal-files`/classic); offline from-source Flathub build (no `--filesystem=home`). |
| **On-disk & wire compatibility** | Portable `settings.json` v10 additive schema (legacy bare Supertonic `PerVoice` keys remain readable/writable), portable `benchmark.json` (keyed `Profiles` + legacy top-level fallback), additive IPC JSON protocol (`ProtocolJson`). |
| **Build/test discipline** | Single-process Linux test runs (`dotnet test VibeSuperTonic.linux.slnx -m:1`), no uncoordinated `BaseOutputPath` changes breaking `pack-zip.ps1`, and every regression test verified failing before the fix / under sabotage. |

---

## 2. Verified Audit Inventory

### 2.1 Confirmed Functional, Concurrency, Memory-Safety & UX Bugs

| Area | Location | Defect |
|---|---|---|
| **Core SSML** | `Core/Text/SsmlFragments.cs:388-389` | Filters all `xml:lang` attributes through `SupertonicLanguages.FromTag` — silently drops Hebrew (`he`) and Chinese (`zh`) even when targeting Piper/Kokoro/BlueTTS. |
| **Core Session** | `Core/Session/SpeechSession.cs:579, 602, 907-913` | Only casts `SynthesisOptions` to `SupertonicOptions` for effective language (ignoring Kokoro/BlueTTS language for pronunciation rules & text cleanup) and ignores `PiperOptions.LengthScale` for model speed. |
| **Core Settings** | `Core/Settings/SettingsSchema.cs:226-239, 414-458` | `IsVoiceOverrideEffectivelyGlobal` / Windows migration omits v10 `CfgScale` and `Precision`. |
| **Core Hygiene** | `Core/Install/StoreHygiene.cs:171-253` | Misses orphan `bluetts-renikud` / `bluetts-cloner` `.optcache` entries when optional packs are removed while other BlueTTS voices remain. |
| **Core Piper Calib** | `Core/Synthesis/Piper/PiperRate.cs:274-279` | `ProbeTextForLanguage` only handles EN/HE — Russian, Ukrainian, Arabic, and Chinese Piper voices calibrate on English text. |
| **Onnx.Shared Kokoro** | `Onnx.Shared/Kokoro/KokoroDictPhonemizer.cs:352` | Dead ternary `(british ? "li" : "li")`; concurrent first-load races across 100k-entry JSON / 64k-entry phrase tables (no `SemaphoreSlim`). |
| **Daemon Clone** | `Daemon/DaemonServer.Voices.cs:1369` | `VoiceCloneAsync` passes Supertonic's `Execution.Threads` (e.g. 2 CUDA threads or `Auto`) to CPU `BlueTtsVoiceCloner` instead of `AuxiliaryCpuThreads`. |
| **Daemon Dispose Race** | `Daemon/EngineRegistry.cs:2953-3011` | `Dispose()` disposes live `ISynthesizer` instances *before* `_backgroundWork.Drain(...)` — concurrent background calibration/load can hit a disposed native ORT session. |
| **Daemon Fallback Race** | `Daemon/EngineGpuFallbackSynthesizer.cs:406-455` | Lacks `_activeCalls` refcounting (can dispose old native session while another caller is in-flight), holds `_gate` across multi-second CPU session rebuild, and skips `UsageRecorder`. |
| **Daemon Lock + I/O** | `Daemon/EngineRegistry.cs:2714` | `CanStream()` calls `_precisionForVoice` (triggering filesystem VoiceStore scan) while holding `EngineRegistry._gate`. |
| **Daemon Hash & Progress** | `Daemon/PhononVoiceStore.cs:238`; `Daemon/DaemonServer.cs:1038`; `Daemon/Program.cs:741` | Order-dependent stamp hash; `UpdateApplyAsync` uses `Progress<T>` instead of `InlineProgress<T>`; `AppUpdateService` captures startup `gpuUnavailable` instead of live GPU state. |
| **SpeechD Discovery** | `SpeechD/InstalledVoices.cs:97-111` | Lists Supertonic voices whenever `voice_styles/*.json` exists without checking `models/onnx/`. |
| **Linux UI Copy & Activation** | `Ui/PronunciationsTab.cs:213`; `Ui/VoicesTab.cs:628-641, 832`; `Ui/TuneTab.cs:900, 1034, 1293-1305` | Tells users Match is *"Always a regular expression"* when `PronunciationsConfig.Compile` actually calls `Regex.Escape`; single-speaker voices have **no `Use` button** on `VoicesTab`; `VoicesTab:832` hardcodes `VoiceId.ForSupertonic`; `TuneTab` disables global knobs under `"All voices"` based on the active voice's engine and defaults to `"supertonic:M1"`. |
| **Linux UI Clipping** | `Ui/VoicesTab.cs:579-738` (and 8 other views) | Installed rows sum to ~884 px (single-speaker) and ~1,104 px (multi-speaker) in ~850 px viewport — `Remove` button clips off-screen at default 900×700! BlueTTS strip (~1,100 px), download rows (~1,060 px), `AboutTab.modeRow`, `ShortcutsTab` (520 px box), `UpdateBanner` (4 right-docked buttons ~460 px), `ReaderTab` header, `PronunciationsTab`, `FirstRunView`, and 19+ non-wrapping `CheckBox`es clip at narrow widths or 125–200% DPI. |
| **Linux UI Races & Leaks** | `Ui/SettingsFile.cs:30-67`; `Ui/EngineOfflineBar.cs:50-58`; `Ui/MainWindow.cs:132-140`; `Ui/UpdateBanner.cs:140`; `Ui/ExportTab.cs:103` | `SettingsFile.WriteGate` does not guard Read-Modify-Write (lost updates); leaked timers (`EngineOfflineBar`, `MainWindow.Opened`), leaked `xdg-open` `Process` handle, unsubscribed `StateChanged` event. |
| **Windows 32-Bit x86 OOM** | `Engine/Synth/WindowsEngineManager.cs:614-617, 802-821`; `Launcher/Ui/VoicesTab.cs:241-243`; `Engine/SapiEngine.cs:1240-1290` | `_x86LoadGate` does not wait for `InFlight == 0` before loading incoming engine (two 500 MB models resident simultaneously in 2 GB x86 VA space); `_kokoroPhonemizer` / `_polyg2p` not unloaded on x86 switch; Launcher's `Environment.Is64BitProcess` check is always `true` (defaults 32-bit SAPI hosts to ~710 MB Kokoro FP32); `StreamPcm` holds `GCHandleType.Pinned` across multi-second `Thread.Sleep(50)` loops fragmenting LOH. |
| **Windows Supertonic Coupling** | `Launcher/Voices.cs:255-259`; `Launcher/Integrity/Checks.cs:583-646`; `Launcher/Ui/VoicesTab.cs:192-210`; `Launcher/Ui/TuneTab.cs:138-140`; `Launcher/Ui/BenchmarkTab.cs:39-87`; `Engine/Settings/BenchmarkProfileCache.cs:37-76` | Zero-voice install registers 10 dead `M1..F5` SAPI voices; Repair auto-downloads OpenRAIL-M Supertonic without consent; `VoicesTab` cites wrong HF repo `supertonic-2` and bypasses `Core/Models/SupertonicVoiceInstaller`; `TuneTab` locks Engine Speed globally for all engines; `BenchmarkTab` varies `TotalStep` on non-diffusion engines with English-only text; Windows ignores `BenchmarkStore.LoadFor`/`TrySaveFor` (clobbering per-engine profiles in shared portable folders) and `WindowsEngineManager:578` hardcodes `profileApplied = false` for non-Supertonic engines. |
| **Cross-Platform Settings Drift** | `Engine/Settings/EngineSettings.cs` vs `Launcher/EngineSettings.cs` vs `Daemon/HostConfig.cs` + `Ui/SettingsFile.cs` | 3 divergent settings schemas: Linux writes non-Supertonic voices to `VoiceId` leaving `DefaultVoice` unchanged; Windows reads/writes `DefaultVoice` and ignores `VoiceId`. `Engine` defaults (`TotalStep=8, EngineSpeed=1.05`) disagree with `Launcher` (`6, 1.0`) and scope rules disagree with `Core/Settings/SettingsScope.cs`. |
| **Packaging & Build Traps** | `build/pack-zip.ps1:73-114`; `build/pack-appimage.sh:109-139`; `build/check-composed-tree.sh:72-74`; `.github/workflows/flathub.yml:44-47`; `build/aur/PKGBUILD:13` | `pack-zip.ps1` does not clean publish dirs (stale DLLs can ship); `pack-appimage.sh` bypasses `check-composed-tree.sh`; `check-composed-tree.sh` only checks `bluetts-voices.json`; `flathub.yml` omits `models-manifest.json`; `PKGBUILD` drifted at `0.3.2`. |

---

### 2.2 Hardcoded Supertonic & Multi-Engine Duplication Hotspots

1. **Silent Supertonic fallbacks**: `EngineCapabilities.For`/`TryGet` (`Core/Synthesis/EngineCapabilities.cs:265-288`), `VoiceId.MayBePiper` (`Core/Synthesis/VoiceId.cs:168`), `VoicePicker.Locate`/`GuessEngine` (`Core/Synthesis/VoicePicker.cs:165-173, 306-322`), `SettingsScope.SupertonicOnlyKeys` & `bool isPiper` (`Core/Settings/SettingsScope.cs:63-121`), `ModelSet.Fingerprint` (`Core/Synthesis/ModelSet.cs:42-63`), `CpuBudget.NonSupertonicIntraOpThreads` (`Core/Synthesis/CpuBudget.cs:85`), `EngineExecutionPolicy` cross-engine fallback to `storedSupertonicProfile` (`Core/Synthesis/EngineExecutionPolicy.cs:238-262`).
2. **Supertonic outside unified `Onnx.Shared` & engine registries**: `Onnx.Ort/OrtSynthesizer.cs` + linked `Engine/Synth/SupertonicSdk.cs` bypass `OrtSessionFactory` and duplicate `OptCacheManager` (`OptimizedGraphCache`, 177 LOC) + `WavWriter`. On Linux, `ProviderSwitchingSynthesizer` (1,170 LOC) vs `EngineGpuFallbackSynthesizer` (490 LOC) duplicate fallback state machines; on Windows, `SupertonicAdapter` (960 LOC) holds process-global static DirectML/telemetry state outside `WindowsEngineManager._slots`.
3. **6 parallel voice-store / disk-discovery implementations**: 4 copy-pasted stores in `Daemon/` (`Piper`, `Kokoro`, `Phonon`, `BlueTts`), raw inline checks in `HostConfig`, `DaemonServer.Voices`, `MainWindow.HasAnyInstalledEngine`, `SpeechD/InstalledVoices`, and 5 separate uncached disk scanners on Windows (`WindowsEngineManager`, `Launcher/Voices`, `InferenceReport`, `ExportTab`, `Checks`).
4. **Duplicated engine metadata**: Kokoro prefix-to-language table exists in 3 places; BlueTTS language list in 2 places; precision normalization in 3 places; OptCache owner tags scattered in 7 files; RAM estimates drifted across 4 files; `IsEmojiCodePoint` in 3 divergent copies; Hebrew date/number/time normalization duplicated (~1,000 LOC between `PhonikudG2p` and `HebrewTextNormalizer`); 5 catalogs + 5 installers duplicate ~2,600 LOC in `Core/Models/`; `PhonikudPhonemizer` & `RenikudPlusPhonemizer` duplicate ~220 LOC of lazy unloadable session management.
5. **Layer violations**: Native `NativeLibrary`/P/Invoke inside pure-managed `Core` (`Core/Synthesis/BlueTts/Polyg2pLibrary.cs:78-110`); Linux `[DllImport("libc")]` inside cross-platform `Onnx.Shared` (`Onnx.Shared/BlueTts/BlueTtsVoiceCloner.cs:58-65`); `PiperSynthesizer` wrong namespace (`VibeSuperTonic.Onnx.Ort`) + reflection `phonemizer.GetType().Name == "EspeakPhonemizer"` (`Onnx.Shared/Piper/PiperSynthesizer.cs:117, 136`); `KokoroCatalog` depending on `PiperLicence`/`PiperCatalogFile`.
6. **Build/CI duplication**: ORT `1.22.1`, `polyg2p`, `espeak-ng`, `ffmpeg` pins, `<VstVersion>` parsing, catalog file lists, `LICENSE-MODELS.txt` prose, 4 Python catalog checkers (~890 LOC), 80-line PowerShell PE parser, and 3 Linux GPU installer scripts duplicated across `build/` and `.github/workflows/`.

---

### 2.3 Performance, Latency & Memory Bottlenecks

| Category | Exact Bottleneck | Impact |
|---|---|---|
| **ORT Sessions & Threads** | `OrtSessionFactory.cs:61-68`: separate intra-op thread pool per session (4× pools for Supertonic/BlueTTS, 2× for Phonon), `session.intra_op.allow_spinning` never set to `"0"`, `EnableCpuMemArena = !isGpu` disables CPU arena on hybrid GPU graphs; serial multi-graph loads (`BlueTts`, `Supertonic`, `Phonon`); `InferenceSession` created while holding `_lifecycle.SyncRoot` in `Ort`/`Piper`/`Kokoro`/`Phonon`. | Extra idle CPU/battery burn, wasted arenas, slow cold starts, blocked `Dispose()`. |
| **OptCache I/O** | `HasExternalData` scanned 2×–3× per session; write-probe temp file created/deleted on every miss; `SetLastWriteTimeUtc` on every hit; double `.optcache` dir scan per miss. | Unnecessary disk writes & cold-load latency. |
| **Per-Step Native/Tensor Churn** | `PhononSynthesizer` allocates `RunOptions` + `CancellationTokenRegistration` per LM step; `PhononKvSlab` allocates 33 `OrtValue` wrappers + arrays per step and permanently pinned POH slabs that never shrink; `BlueTtsSynthesizer` allocates tensors + `NamedOnnxValue` list inside diffusion loop + 3 audio copies; `SupertonicSdk` uses LINQ `.First(...)` inside diffusion loop & half Box-Muller. | GC pressure, native wrapper overhead, slower RTF. |
| **Hot-Path Filesystem & Locks** | `MachineFacts.Current` runs recursive `ModelSet.Fingerprint` + `/sys/class/power_supply` on every `Decide()` (incl. 1 Hz UI polling & warm `Select`); all 4 VoiceStores run O(N) `EnumerateFiles`/`stat` on every lookup; `SpeechD/InstalledVoices` runs 200+ `stat`s before checking stamp; `_utteranceGate` held across multi-second cold ONNX loads; `DaemonLog.Write` & Windows `SapiEngine` open/stat/append/close log files synchronously on hot paths. | Added hotkey latency, stalls during cold loads, continuous background disk/CPU wakeups. |
| **Memory & GC Stalls** | `EngineRegistry.ScheduleIdleMemoryTrim`: 150 ms sleep + 2 blocking compacting Gen2 GCs; static `EstimatedRamMb` blind to actual RSS and CUDA VRAM; `KokoroDictPhonemizer`/`KokoroCjkDictPhonemizer` pin 200k+ entries in Gen2 forever with zero idle-unload. | Stop-the-world pauses, inaccurate eviction under GPU/multi-engine load. |
| **Audio, IPC & SpeechD** | `PulseAudioSink` `PreBuf = Default` (~150 ms hidden prebuffer penalizing streaming Phonon); 50 Hz blocking `pa_simple_get_latency`; new PulseAudio sink per earcon; `RenderChunkSamples = 32,768` creates ~175 KB LOH base64/JSON strings (~500 KB LOH churn per 0.74 s audio); `vst-speechd` forks/execs `vst-ctl` + thread per utterance (4 hops + 250 ms SIGTERM teardown); `StreamingChunkPostProcessor` uses O(N) `List<short>.RemoveRange(0, ...)`. | ~150 ms wasted TTFA, LOH Gen2 churn on long exports/SpeechD, sluggish Orca interrupt turnaround. |
| **Daemon Startup & D-Bus** | `Program.cs:659..808` runs 3 sequential D-Bus startups (incl. up to 10 s portal timeout) between `Bind()` and `RunAsync()`; opens up to 5 separate D-Bus connections; `TrayIcon` polls every 15 s instead of `NameOwnerChanged`. | Hotkey presses stall behind slow desktop portals; unnecessary background wakeups. |
| **Text, Phonemizers & AOT** | 82 `RegexOptions.Compiled` vs 6 `[GeneratedRegex]` (degrade to interpreted under NativeAOT); `BlueTtsIpaText.ChunkPhonemes` O(N²) re-normalization; `WordPieceTokenizer.EncodeCharLevel` normalizes per char; `RenikudPlus` double-NFD + triple-loop 2-element softmax; `HebrewTextNormalizer` runs 16 regexes unconditionally + `BigInteger` on small ints; `EspeakPhonemizer.SingleCharCache` is ASCII-only (misses IPA); `Polyg2pLibrary` `AllocCoTaskMem` per call; `KokoroCjkDictPhonemizer` `Substring` inner loops. | Higher TTFA on long/non-English passages and larger JIT/AOT overhead. |
| **UI Responsiveness** | Linux: `DaemonClient.Connect()` blocks UI thread up to 60 ms on every IPC call; `VoicesTab` rebuilds 600–1,000+ non-virtualized controls per search keystroke (no debounce); `PronunciationsTab` compiles `RegexOptions.Compiled` per keystroke; `Program.EnsureHotkeyClient` blocks up to 5.5 s. Windows: `MonitorTab` Restart Manager + registry checks, `StatusTab` `Checks.RunAll()`, and `VoicesTab` 400 KB JSON catalog parses run synchronously on WinForms UI thread; `RenderHost` spawns a fresh process per candidate and mutates live `settings.json`; `MfAudioEncoder` hardcodes 44.1 kHz. | Noticeable UI stutter/freezes and slow Windows sweeps/exports. |
| **CI Speed** | `.github/workflows/build.yml:207-213` compiles LAME + ffmpeg from source on every Linux push/PR without `actions/cache` (~3 min wasted per run). | Slow PR feedback loop. |

---

## 3. Phased Revamp Roadmap

Each phase is scoped to be independently buildable, testable, and shippable without destabilizing active releases.

### Phase 0 — Immediate Bug, Safety & Quick-Win Fixes (Low Risk, High Impact) — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Gate 1:** `3,185/3,185` Linux tests passing (`Core` 2,284, `Daemon` 542, `SpeechD` 157, `Ui` 202; `0` warnings, `0` errors); Windows solution (`VibeSuperTonic.slnx -p:EnableComHosting=false`) cross-compiles cleanly with `0` warnings, `0` errors.
> - **Gate 2:** Reviewer PASS + Challenger PASS.

**Goal:** Eliminate every confirmed crash/race/correctness/32-bit-OOM bug and highest-ROI hot-path regressions before structural refactoring.

1. **Core correctness fixes:**
   - `SsmlFragments.cs:388-389`: Preserve normalized BCP-47 `xml:lang` engine-agnostically instead of filtering through `SupertonicLanguages.FromTag`.
   - `SpeechSession.cs:579, 602, 907-913`: Add virtual `EffectiveLanguage` and `EffectiveEngineSpeed` on `SynthesisOptions` so Kokoro, BlueTTS, and Piper (`LengthScale`) participate identically.
   - `SettingsSchema.cs:226-239, 414-458`: Include v10 `CfgScale` and `Precision` in override equality and migration.
   - `PiperRate.cs:274-279`: Route `ProbeTextForLanguage` through `VoiceSampleText` so RU/UK/AR/ZH Piper voices calibrate in native script.
   - `KokoroDictPhonemizer.cs:352`: Fix `(british ? "li" : "li")` typo and add `SemaphoreSlim` load deduplication in `KokoroDictPhonemizer` & `KokoroCjkDictPhonemizer`.
   - `StoreHygiene.cs:171-253`: Track optional sub-pack cache owners (`bluetts-renikud`, `bluetts-cloner`) independently.
2. **Linux Daemon & SpeechD safety + latency quick wins:**
   - `DaemonServer.Voices.cs:1369`: Pass `executionCoordinator.AuxiliaryCpuThreads` to `BlueTtsVoiceCloner`.
   - `EngineRegistry.cs:2953-3011`: Drain `_backgroundWork` *before* disposing resident `ISynthesizer`s; move `_precisionForVoice` outside `_gate` in `CanStream` (`2714`).
   - `PhononVoiceStore.cs:238`: Switch stamp accumulation to order-independent `xor + sum`.
   - `DaemonServer.cs:1038`: Switch `UpdateApplyAsync` to `InlineProgress<T>`; `Program.cs:741`: pass live GPU health delegate to `AppUpdateService`.
   - `SpeechD/InstalledVoices.cs:97-111`: Require `models/onnx/` before advertising Supertonic voices.
   - `Program.cs:659..808`: Start `server.RunAsync()` immediately after `Bind()`; run `tray`/`mpris`/`shortcuts` startup concurrently in background.
   - `DaemonServer.Render.cs:38`: Reduce `RenderChunkSamples` to `8,192` (strictly below LOH threshold).
   - `PulseAudioSink.cs:88-96`: Lower `PreBuf` from `Default` (~150 ms) to ~30 ms for streaming TTFA.
3. **Linux UI correctness & critical clipping fixes:**
   - `PronunciationsTab.cs:213`: Fix false regex hint to describe literal text matching.
   - `VoicesTab.cs:628-641, 832`: Add `Use` button on all installed voices; fix `VoiceId.ForSupertonic` -> `VoiceId.For(desc.Engine, style)`; fix `VoicesTab` row & toolbar clipping with star-sized `Grid` / `WrapPanel`.
   - `TuneTab.cs:900, 1034, 1293-1305, 1588`: Stop defaulting to `"supertonic:M1"`, allow editing global knobs under `"All voices"`, and gate `steps` display on `SupportsDiffusionSteps` (also `StatusTab:129` and `ExportTab:657`).
   - Fix timer/process/event leaks (`EngineOfflineBar`, `MainWindow.Opened`, `UpdateBanner`, `ExportTab`).
4. **Windows 32-bit x86 safety & Supertonic-optional fixes:**
   - `WindowsEngineManager.cs:614-617, 802-821`: Drain `InFlight == 0` before loading an incoming engine on 32-bit x86; unload `_kokoroPhonemizer` & `_polyg2p` on x86 switch.
   - `Launcher/Ui/VoicesTab.cs:241-243`: Replace dead `Environment.Is64BitProcess` check with explicit 32-bit-safe `int8` default for Kokoro; switch Supertonic install/remove to `Core/Models/SupertonicVoiceInstaller` (fixes `supertonic-2` URL).
   - `Engine/SapiEngine.cs:1240-1290`: Pin only around the short `write` P/Invoke slice, never across `Thread.Sleep(50)` loops.
   - `Launcher/Voices.cs:255-259` & `Checks.cs:583-646`: Stop registering 10 dead `M1..F5` SAPI voices on 0-voice installs; make Repair engine-agnostic with explicit consent; gate `TuneTab` `_engineSpeed` lock, `BenchmarkTab` `TotalStep`/sample text, `ExportTab` `_forceDml`, and `InferenceReport` on `EngineCapabilities` / `EngineExecutionPolicy`.

**Exit gate:** Zero regressions on full Linux + Windows test suites; every bug above covered by a new regression test verified failing prior to fix.

#### Windows-Only Runtime Verification Checklist

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest`:

- [x] Run `VibeSuperTonic.Launcher.Tests` (including `Phase0DLauncherTests.cs`) on Windows 10 VM (`140 / 140` passed, 0 warnings, 2026-12-31).
- [x] 32-bit `win-x86` SAPI host (`TestHarness --stress` Stress 13) multi-engine switching stress test (`BlueTTS -> Supertonic -> Kokoro -> Phonon -> Phonikud`) passed on Windows 10 VM (peak WS `752 MB`, Phonon dropped to `233 MB`, 0 deadlock).
- [x] `SapiEngine.StreamPcm` paced playback & `SPVES_ABORT` interrupt test (`TestHarness` Step 4 `76 ms` & Stress 11 `187 ms`, item 35 exact abort byte total) passed on Windows 10 VM.
- [x] 0-voice registration & `--config` smoke test verified (`x64=0, x86=0` tokens, exit 0) plus unit-verified `Phase0DLauncherTests`; interactive visual desktop click-through remains optional.

---

### Phase 1 — Unified Engine Contract, Zero Supertonic Special-Casing & Shared Storage (Architectural Core) — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Gate 1:** `3,220/3,220` Linux tests passing (`Core` 2,293, `Daemon` 568, `SpeechD` 157, `Ui` 202; `0` warnings, `0` errors across `VibeSuperTonic.linux.slnx` Release); Windows x64 (`VibeSuperTonic.slnx -p:EnableComHosting=false` Release) and x86 (`VibeSuperTonic.Engine.csproj -p:Platform=x86` Release) cross-compiles clean with `0` warnings, `0` errors; `DummySixthEngineExitGateTests` passing via 1 descriptor + 1 provider.
> - **Gate 2:** 4 Reviewer shards PASS + 2 Challenger shards PASS.

**Goal:** Adding a 6th engine touches **one** descriptor + **one** provider module instead of 20+ scattered switches. Supertonic becomes an equal peer engine on both Linux and Windows.

1. **Single source of truth in `Core`:**
   - Expand `EngineDescriptor` (`Core/Synthesis/EngineCapabilities.cs`) to own `StoreFolderName`, `OptCacheOwnerPrefix`, `GpuEligibility(precision, provider)`, `SupportedSettingKeys`, `DefaultSampleRate`, `EstimatedRamMb(precision)`, `SupportedLanguages`, and `UsesDiffusionSteps`.
   - Remove silent Supertonic fallbacks in `EngineCapabilities.For`/`TryGet`, `VoicePicker`, `SettingsScope` (retire `SupertonicOnlyKeys` & `bool isPiper`), `ModelSet`, and `CpuBudget` (rename `NonSupertonicIntraOpThreads`).
   - Unify `EngineExecutionPolicy.DecideForEngine` into a single engine-agnostic pipeline taking `(EngineDescriptor, BenchmarkProfile?, BenchmarkMachine?, ...)` — eliminating cross-engine Supertonic fallback.
   - Extract `Core/Models/CatalogBase.cs` + `VoiceInstallerBase.cs` (unifying `CatalogLicence`/`CatalogFile` and collapsing ~1,500 LOC of duplicated catalog/prune/mirror code).
   - Consolidate `Core/Settings/` (`SettingsDocument`, `ScopedSettingsResolver`, `AtomicFile` writer, `Pronunciations`) so Linux (`Daemon` + `Ui`) and Windows (`Engine` + `Launcher`) share **one** schema, **one** default table, and **one** active-voice key (`VoiceId`, keeping `DefaultVoice` synced for legacy readers).
   - Move `PiperVoiceStore`, `KokoroVoiceStore`, `PhononVoiceStore`, `BlueTtsVoiceStore` + a new `SupertonicVoiceStore` (requiring both `onnx/` and `voice_styles/`) onto a single shared `StampCachedVoiceStore` in `Core/Models/` — deleting the 5 duplicated Windows scanners, `MainWindow.HasAnyInstalledEngine`, and `SpeechD/InstalledVoices`'s parallel layout rules.
2. **Unify all 5 engines in `Onnx.Shared`:**
   - Move `OrtSynthesizer` + `SupertonicSdk` into `Onnx.Shared/Supertonic/SupertonicSynthesizer.cs` using `OrtSessionFactory`, `OptCacheManager`, and `OrtDrainGate`; delete legacy `OptimizedGraphCache` (177 LOC) and `WriteWavFile`.
   - Fix layer violations: move `Polyg2pLibrary.cs` from `Core` into `Onnx.Shared/BlueTts/`; remove raw `[DllImport("libc")]` from `BlueTtsVoiceCloner.cs`; fix `PiperSynthesizer` namespace to `VibeSuperTonic.Onnx.Shared.Piper` and extend `IPhonemizer` (`PhonemeType`, `PreloadAsync`, `CancellationToken`) to eliminate `GetType().Name == "EspeakPhonemizer"` reflection.
   - Extract `UnloadableOnnxSession<T>` (collapsing ~220 LOC between `PhonikudPhonemizer` & `RenikudPlusPhonemizer`, unifying `_loadGate` outside `_lifecycle.SyncRoot` across all 5 synthesizers) and bounded LRU `VoiceCache<T>` (replacing 4 cliff-eviction caches).
3. **Unify Linux & Windows Engine Hosts:**
   - **Linux:** Merge `ProviderSwitchingSynthesizer` (1,170 LOC) + `EngineGpuFallbackSynthesizer` (490 LOC) into **one** `ResilientSynthesizer` with `_activeCalls` refcounting, off-gate CPU rebuild, `yieldedAny` mid-stream fallback, and `UsageRecorder` for all engines. Move Supertonic into `EngineRegistry._slots` (`OwnsInstances => true`), make `_current` nullable, promote `IEngineProvider` to own options building, warmup, preload, calibration (moving the 430-line Piper calibrator out of `EngineRegistry`), and catalog/install/remove (`IVoiceCatalogProvider`, deleting ~1,300 LOC from `DaemonServer.Voices.cs`).
   - **Windows:** Dissolve `SupertonicAdapter`'s static global state into a `WindowsExecutionCoordinator` owned by `WindowsEngineManager`, move Supertonic into `WindowsEngineManager._slots`, wire Windows (`BenchmarkProfileCache`, `WindowsEngineManager`, `ThreadSweep`, `Checks`, `MachineSweepPanel`) to `Core`'s multi-engine `BenchmarkStore.LoadFor`/`TrySaveFor` + `EngineExecutionPolicy.DecideForEngine`, and extract a tiny WinForms-free `VibeSuperTonic.Windows.Common` (`DataPaths` with unified Registry64/32 probe, `MachineId`, `PowerSource`, `SapiTokenNaming`, telemetry DTOs).

**Exit gate:** Adding a dummy 6th test engine in unit tests requires registering only 1 descriptor + 1 provider; zero Supertonic-only code paths remain in `EngineRegistry`, `DaemonServer`, `WindowsEngineManager`, or `EngineExecutionPolicy`.

#### Windows-Only Runtime Verification Checklist (Phase 1)

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest`:

- [x] Run `dotnet test src/VibeSuperTonic.Launcher.Tests/VibeSuperTonic.Launcher.Tests.csproj` (`140 / 140` passed on Windows 10 VM, 2026-12-31).
- [x] Run `build/pack-zip.ps1` and `build/check-zip-tree.ps1` on Windows 10 VM (both default `79.59 MB` SHA-256 `1a79cf014c27e3871eb1d213c884d233bee7c07b5ae37d272bd418128e73cdc0` and `-IncludeTestHarness` `80.5 MB` passed all `0.4.0` `ProductVersion`, `VibeSuperTonic.Windows.Common.dll`, and zero-`DirectML.Debug.dll`/`.pdb`/GPL checks).
- [x] Run `tools\VibeSuperTonic.TestHarness.exe` (Steps 1–12 `ALL TESTS PASSED`, x64 `--stress` `ALL PASSED`) on Windows 10 VM.
- [x] Run 32-bit `win-x86` SAPI switching stress (`tools-x86\VibeSuperTonic.TestHarness.exe --stress` `ALL PASSED`, 5 engines peak `752 MB` with FP32 Kokoro installed, Phonon evicted cleanly to `233 MB`).

---

### Phase 2 — Performance, Latency & Memory Optimization (Benchmark-Gated) — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Benchmarks & Verified Results (`docs/PHASE2-BENCHMARKS.md`):** Cold OptCache TTFA reductions `-10.4%` to `-23.0%` across Supertonic/Piper/Phonon/BlueTTS; Kokoro Short TTFA `-12.0%`; `vst-speechd` direct binary UDS TTFA `99.75 -> 85.85 ms` (`-13.9%`), `STOP` `1.17 -> 0.21 ms` (`-82.1%`); `vst-ctl --version` `2.92 ms` (`-13.4%`); `0` `RegexOptions.Compiled` across `src/`; `0` `.write-probe-*` on hot reload; non-blocking GC + `malloc_trim`; `FinishUtteranceLaunch` `EngineLease` + `_current` re-confirm; reverted regressive `allow_spinning="0"` and default `VST_ORT_GLOBAL_POOL=1` experiments (retained opt-in).
> - **Gate 1:** `3,296/3,296` Linux tests passing (`Core.Tests` 2,325, `Daemon.Tests` 607, `SpeechD.Tests` 162, `Ui.Tests` 202; `0` warnings, `0` failures); `pack-tar.sh -v 0.4.0` + `check-budgets.sh` + `check-speechd-payload.sh` PASS; cross-targeted Release `VibeSuperTonic.slnx` and `VibeSuperTonic.Engine x86` PASS (`0` warnings).

**Goal:** Faster time-to-first-audio, lower idle CPU/RAM/VRAM, zero LOH churn, zero hot-path filesystem thrashing. Every ORT/runtime change is gated by before/after measurements on real models.

1. **ORT runtime & session efficiency (`Onnx.Shared`):**
   - Benchmark and enable `session.intra_op.allow_spinning = "0"` and `OrtEnv` global thread-pool sharing (`DisablePerSessionThreads`) for multi-session engines (Supertonic 4, BlueTTS 4, Phonon 2); benchmark `EnableCpuMemArena = true` on GPU providers.
   - Parallelize multi-graph session loads (`BlueTts`, `Supertonic`, `Phonon`, `Piper` + `Phonikud`).
   - Compute `OptCacheManager.HasExternalData` once per load, cache directory writability per path, and drop mtime writes on every cache hit.
   - Eliminate per-step allocations: hoist `RunOptions` + `CancellationTokenRegistration` in `PhononSynthesizer`; reuse `OrtValue[]`/shape arrays in `PhononKvSlab` and release POH slabs on idle unload; reuse `NamedOnnxValue` list and convert `DenseTensor.Buffer.Span` directly to `short[]` in `BlueTtsSynthesizer` and `SupertonicSdk` (removing LINQ `.First` + using both Box-Muller outputs).
2. **Hot-path I/O, locking & GC hygiene (`Daemon`, `Core`, `Linux.Audio`):**
   - Cache `ModelSet.FingerprintFor` by directory mtime (invalidated on store mutations) and cache `PowerState()` for 3 s; make all VoiceStores O(1) directory-mtime checked; drop per-reload `.write-probe-*` creation in `HostConfig.Reload`.
   - Move cold ONNX loads (`engines.Select`, `RunStartupSelection`, `RenderAsync`) *outside* `_utteranceGate` (relying on per-slot `SemaphoreSlim`).
   - Replace `ScheduleIdleMemoryTrim`'s 150 ms sleep + double blocking Gen2 GC with post-disposal non-blocking `GC.Collect(2, Optimized, blocking: false)` + `malloc_trim(0)`. Track real `/proc/self/statm` RSS alongside VRAM budget, and only subtract external RAM after confirmed unload.
   - Replace `StreamingChunkPostProcessor`'s `List<short>.RemoveRange(0, ...)` with a ring buffer + `ArrayPool<short>`.
   - Make `DaemonLog.Write` and Windows `SapiEngine` trace logging buffered/async.
   - Throttle `SpeechSession` latency polling (~100 ms interpolation instead of 50 Hz `pa_simple_get_latency`) and reuse a lazy idle-closed cue sink for `EarconPlayer`.
   - Unify the 5 Linux D-Bus connections into one shared `DbusSessionHub` and replace `TrayIcon`'s 15 s polling with `NameOwnerChanged`.
3. **SpeechD & Windows RenderHost acceleration:**
   - **Linux `vst-speechd`:** Connect directly to `vibesupertonicd`'s Unix socket (sharing lightweight `DaemonClient` with `vst-ctl`, still NativeAOT) + add opt-in binary length-prefixed PCM frame mode (`Request.BinaryAudio = true`) over the same UDS — eliminating per-utterance `vst-ctl` fork/exec, `StderrPump` threads, 250 ms SIGTERM teardown, and base64 overhead.
   - **Windows `RenderHost` & `MfAudioEncoder`:** Add persistent multi-candidate `RenderHost` mode with per-run env/stdin overrides (eliminating per-candidate process churn and live `settings.json` mutation), replace `dynamic` SAPI token loops with direct token lookup, and support native engine sample rates (22.05/24/44.1 kHz) without forced upsampling.
4. **Phonemizer, text pipeline & NativeAOT speedups:**
   - Convert all 82 static `RegexOptions.Compiled` regexes across `Core` and `Onnx.Shared` to `[GeneratedRegex]`.
   - Fix `BlueTtsIpaText.ChunkPhonemes` O(N²) normalization, `WordPieceTokenizer.EncodeCharLevel` per-char normalization, `RenikudPlus` double-NFD & `ExactMap` scratch pooling, `HebrewTextNormalizer` fast-path guards + shared Hebrew normalizer with `PhonikudG2p`, `KokoroCjkDictPhonemizer` `GetAlternateLookup<ReadOnlySpan<char>>()` + idle-unloadable lexicons, `EspeakPhonemizer` IPA char cache, and `Polyg2pLibrary` stackalloc/cached UTF-8 lang pointers.

**Exit gate:** Measurable improvements recorded in `docs/` for TTFA, daemon idle CPU/RSS, SpeechD interrupt latency, long export LOH bytes, and `vst-ctl` startup (<10 ms preserved).

#### Windows-Only Runtime Verification Checklist (Phase 2)

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest` (plus quiet-host Linux follow-up):

- [x] Run `dotnet test src/VibeSuperTonic.Launcher.Tests/VibeSuperTonic.Launcher.Tests.csproj` (`Phase2WindowsBenchAndExportTests` passed) and live `--sweep --voice kokoro:af_heart --no-gpu --force` (single persistent `RenderHost` process, exit 0, `settings.json` content unchanged, `benchmark.json` saved).
- [x] Verify typed `[ComImport]` SAPI dispatch, `ISpStream.BindToFile` + `WAVEFORMATEX` native sample rates (`22050/24000/44100` across all 5 engines), and `MfAudioEncoder` native-rate MP3/AAC export on Windows 10 VM.
- [ ] Verify DirectML GPU `EnableCpuMemArena` + `EnableMemoryPattern = false` (`ORT 1.22.1`) stability on bare-metal Windows GPU hardware (`SapiEngine` async trace queue flush `engine.log` `366,895 B` and CPU device-loss fallback Stress 10/12 passed on VM; VM has no physical GPU).
- [x] Run quiet-host Linux `Cold Uncached`, `Long (~1,512w)` NDJSON + Binary RTF, and `Idle -> Active RSS` across all 5 engines (`90.1% -> 96.3%` CPU idle, recorded in `docs/PHASE2-BENCHMARKS.md` §6.1).

---

### Phase 3 — UI Architecture, Responsive Layout & Decomposition (Linux Avalonia + Windows WinForms) — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Core & Daemon Measurement Pipeline:** Pure-Core `MeasurementStateStore` (`data/measurement-state.json`, source-generated `MeasurementStateJsonContext`, per-path `SemaphoreSlim` RMW sync, canonical qualified `VoiceId` keying, full `BenchmarkProfile.StalenessAgainst` parity, installed-only pruning, crash `"in_progress"` -> `"needs_measurement"` reset) + `DaemonServer` streaming `BenchmarkStepEvent` (`Request.StreamSteps`), disconnect CTS abort, BlueTTS shared-pack guard, `VoiceRemove` protection, and `PiperCalibrationManager` wait/drain coordination.
> - **Linux Avalonia UI:** `Controls.Ui` (`WrappingTextBlock`, `WrapPanel` banners, `*`-Grid `Ui.FormRow`, `SelectableTextBlock` + Copy diagnostics), engine-agnostic 5-engine `FirstRunView` via daemon `VoiceInstall` IPC, decomposed `Services/` (`SettingsStore`, `AsyncOperationGate`, `DaemonStateStore`, `MeasurementCoordinator`), `Controls/MeasurementDashboardPanel`, `ViewModels/*`, `Views/<Feature>/*`, async `DaemonClient.ConnectAsync` & `SendStreamingAsync`, `MainWindow` clamping, `VoicesTab` `VirtualizingStackPanel` + 150 ms search debounce, `PronunciationsTab` 150 ms preview debounce, `TuneTab` 7 `Expander` sections, and live downloaded-only measurement/tuning dashboard (`Measure Pending`, `Re-measure Selected/All`, Load Guard force retry, `Cancel` saving completed voices).
> - **Windows WinForms Launcher:** Off-UI `MonitorTab`, `StatusTab`, `VoicesTab`; `MeasurementCoordinator` + `MeasurementQueuePanel` downloaded-only measurement queue + `TuneTab` cold-load status/badge; single-UAC `Registration` batching & `RepairPlanner` ordering; `AdvancedTab` `AutoScroll` + dynamic `AutoSize` panels; `GdiResourceTracker` disposing all `ToolTip`/`Font` handles.
> - **LOC Decomposition Note:** Extracted `Services/`, `ViewModels/`, `Controls/`, and `Views/<Feature>/` cleanly while preserving `Ui.Tests` reflection hooks until Phase 5 progressively replaces them (Phase 4/5 will tighten remaining coordinator file sizes cleanly).
> - **Gate 1:** `3,330 / 3,330` Linux tests passed (`Core.Tests` 2,337, `Daemon.Tests` 613, `SpeechD.Tests` 162, `Ui.Tests` 218), `0` warnings, `0` failures; `VibeSuperTonic.slnx` and `VibeSuperTonic.Engine x86` Release cross-builds passed with `0` warnings; all §1 invariants green.

**Goal:** Zero layout clipping at any standard viewport or 100–200% DPI scaling, zero UI-thread stalls, clean MVVM/feature separation, and engine-neutral onboarding.

1. **Linux Avalonia responsive layout system (`src/VibeSuperTonic.Ui/`):**
   - Introduce `Controls/` primitives: `Ui.CheckBox` (wrapping `TextBlock`), `Ui.Banner` (`WrapPanel` action bar + spacing), `Ui.FormRow` (star-sized `Grid` with wrapping labels/hints), `SelectableTextBlock` + "Copy diagnostics" on `StatusTab`/`DiagnosticsPanel`.
   - Convert all remaining fixed-width horizontal `StackPanel`s (`FirstRunView`, `ReaderTab` header, `TuneTab`, `PronunciationsTab`, `ShortcutsTab`, `AboutTab.modeRow`, `ExportTab`, `MainWindow` toolbar) to `WrapPanel` or `*`-sized `Grid`; add `MinWidth`/`MinHeight` + work-area clamping on `MainWindow`, `MaxHeight`+`ScrollViewer` on dialogs, `TextTrimming.CharacterEllipsis` on combos, and collapsible `Expander` sections on `TuneTab`.
   - Replace `FirstRunView` with an engine-agnostic onboarding picker installing via daemon `VoiceInstall` IPC (eliminating the in-process `ModelDownloader` bypass).
2. **Linux UI decomposition & responsiveness:**
   - Split god-classes (`TuneTab`, `VoicesTab`, `PronunciationsTab`, `ReaderTab`, `ExportTab`, `Tabs`) into `Services/`, `ViewModels/`, `Controls/`, `Views/<Feature>/` and extract BlueTTS add-on/cloning UI into an engine-extension dialog.
   - Add transactional off-UI-thread `SettingsStore.UpdateAsync` (fixing all 10 duplicated RMW blocks and lost-update race), `AsyncOperationGate` (replacing 8 ad-hoc `_refreshSeq` flags and fixing `AboutTab`), shared `DaemonStateStore` (eliminating tab-switch IPC rebuild storms), and genuinely async `DaemonClient.ConnectAsync`.
   - Virtualize `VoicesTab` lists (`VirtualizingStackPanel`) and debounce search (`150 ms`) + `PronunciationsTab` preview (`150 ms`, non-compiled regex).
3. **Windows WinForms responsiveness & DPI hygiene (`src/VibeSuperTonic.Launcher/`):**
   - Move `MonitorTab` Restart Manager/registry checks, `StatusTab` `Checks.RunAll()`/`InferenceReport`, and `VoicesTab` catalog parsing off the UI thread.
   - Fix `AdvancedTab` `AutoScroll = true` + `_dataDirResolved` docking, dynamic heights on `VoicesTab` `filterBar`/`ExportTab`/`BenchmarkTab`/`MachineSweepPanel`, widen `MonitorTab` `Voice` column, batch SAPI `Registration.Register()` (single UAC prompt), and dispose `ToolTip`/`Font` GDI handles via `IContainer`.

#### Windows-Only Runtime Verification Checklist (Phase 3)

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest`:

- [x] Run `dotnet test src/VibeSuperTonic.Launcher.Tests/VibeSuperTonic.Launcher.Tests.csproj` (`Phase3LauncherResponsivenessAndMeasurementTests`, `Phase0DLauncherTests`, and `RepairPlannerTests` all passed `140 / 140` on Windows 10 VM after fixing `TuneTab` eager HWND creation and WinForms `AutoInstall` test context).
- [x] Exercise `MainForm` (all 9 tabs materialized & disposed across 5 STA cycles cleanly) and automated live measurement queue / off-UI-thread responsiveness tests on Windows 10 VM.
- [ ] Interactive Windows desktop check: visual 100%–200% DPI scaling (`AdvancedTab` `AutoScroll`, `MonitorTab` `Voice` column, zero truncated labels), interactive `GetGuiResources` GDI count in desktop session (SSH Session 0 reports 0), and live UAC elevation prompt for `Registration` single-UAC batching.

---

### Phase 4 — God-Class Decomposition & Build / Packaging / CI Consolidation — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Daemon decomposition (all files ≤ 585 LOC):** `EngineRegistry.cs` (510, preserving non-partial + zero `PiperCalibrationManager`/`_calibration` tokens) + `EngineSlotManager.cs` (577, unified `AcquireOrLoadSlot`) + `MemoryBudgetManager.cs` (526) + `EngineProviderContracts.cs`/`SupertonicEngineProvider.cs`/`PiperEngineProvider.cs`; `HostConfig.cs` (102) + `LinuxSettings.cs` + `SettingsStore.cs` (457) + `LanguageRouter.cs` (522); `DaemonServer.cs` (378) + `IpcListener.cs` + `EventBroadcaster.cs` + `UtteranceCoordinator.cs` + `RenderService.cs` + `VoiceCatalogService.cs` + `BenchmarkService.cs` + `DaemonStatusService.cs` (deleted `DaemonServer.Voices.cs` & `.Render.cs`).
> - **`Ctl` modularization & `Ui` coordinator tightening:** `Ctl` (`Program.cs` 280, `DaemonClient.cs` 177 with `/dev/null` detached autostart & zero pipes, `StreamRunners.cs` 380, `Formatters.cs` 274, isolated `VibeSuperTonic.Ctl.Tests`); `Ui` coordinators (`TuneTab` 574, `PronunciationsTab` 576, `VoicesTab` 494, `ReaderTab` 496, `ExportTab` 542 — all ≤ 580 LOC while preserving `Ui.Tests` reflection seams).
> - **Build, packaging & CI consolidation:** `<VstOrtVersion>1.22.1</VstOrtVersion>`, `Microsoft_AI_DirectML_SkipDebugLayerCopy` + `VstRemoveDirectMlDebug*` targets, `build/catalogs.txt`, platform-neutral `build/LICENSE-MODELS.txt`, `build/catalog_check_lib.py` + `sys.dont_write_bytecode = True` (0 `__pycache__`), `build/PeInspect.psm1`, `build/gpu-installer-common.sh`, `pack-appimage.sh` sourcing `check-composed-tree.sh`, hardened `pack-zip.ps1` (`-IncludeTestHarness`, clean publish dirs, no Supertonic pre-dirs) & read-only `check-zip-tree.ps1`, AUR `0.4.0` sync + `build/check-version-sync.sh`, `.github/workflows/build.yml` ffmpeg cache & `flathub.yml` manifest/catalog triggers.
> - **Gate 1:** `3,354 / 3,354` Linux tests passed (`Core.Tests` 2,337, `Ctl.Tests` 12, `Daemon.Tests` 625, `SpeechD.Tests` 162, `Ui.Tests` 218), `0` warnings, `0` failures; `VibeSuperTonic.slnx` and `VibeSuperTonic.Engine x86` Release cross-builds passed with `0` warnings; `pack-tar.sh -v 0.4.0` (65M), `pack-appimage.sh -v 0.4.0` (60M), `smoke-test.sh`, `check-speechd-payload.sh`, `check-budgets.sh` (`vst-ctl` 7 ms, `vst-speechd` 6–7 ms), `openvino-pack-sabotage.sh`, `webgpu-pack-sabotage.sh`, `check-version-sync.sh`, and `test-catalog-check-lib.py` all PASS with zero `__pycache__`.

**Goal:** Every file under ~400–600 lines with a single clear responsibility, zero drift across packaging scripts, and faster CI.

1. **Daemon & Ctl modularization:**
   - Split `DaemonServer` (5,238 LOC) into `IpcListener`, `EventBroadcaster`, `UtteranceCoordinator`, `RenderService`, `VoiceCatalogService`, `BenchmarkService`, `DaemonStatusService`.
   - Split `EngineRegistry` (3,171 LOC) into unified `AcquireOrLoadSlot` (~250 LOC saved) + `MemoryBudgetManager` (calibration already moved to Piper provider in Phase 1).
   - Split `HostConfig` (1,666 LOC) into `SettingsStore` + `LanguageRouter`; split `Ctl/Program.cs` (1,348 LOC) into `DaemonClient`, `StreamRunners`, and `Formatters` (redirecting autostarted daemon stdio to `/dev/null`).
2. **Build, packaging & CI DRY (`build/`, `.github/workflows/`):**
   - Centralize `<VstOrtVersion>1.22.1</VstOrtVersion>` in `Directory.Build.props`, exclude `DirectML.Debug.dll` in `Directory.Build.targets`, and maintain a single `build/catalogs.txt` + `build/LICENSE-MODELS.txt` template consumed by `pack-zip.ps1`, `check-zip-tree.ps1`, `pack-tar.sh`, `check-composed-tree.sh`, and `flathub.yml` (fixing missing `models-manifest.json` in `flathub.yml` and missing catalogs in `check-composed-tree.sh`).
   - Source `check-composed-tree.sh` directly inside `pack-appimage.sh`.
   - Harden `pack-zip.ps1`: clean publish directories before `dotnet publish` (or publish to fresh `-o` staging), make `VibeSuperTonic.TestHarness` opt-in (`-IncludeTestHarness`), stop pre-creating Supertonic-only empty folders, and keep `check-zip-tree.ps1` read-only on `$staging`.
   - Extract shared `build/catalog_check_lib.py` (collapsing 4 catalog checkers), `build/PeInspect.psm1` (collapsing duplicated PE parsers), and a shared shell helper for the 3 Linux GPU installers.
   - Cache the store `ffmpeg` build in `.github/workflows/build.yml:207-213` keyed on `build/build-ffmpeg.sh` (~3 min saved per run) and add a CI version-sync check against `build/aur/PKGBUILD` and `build/winget/`.

#### Windows-Only Runtime Verification Checklist (Phase 4)

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest`:

- [x] Run PowerShell AST syntax & live packaging checks on Windows 10 VM: `build/PeInspect.psm1`, `build/pack-zip.ps1` (both default `79.59 MB` without `-IncludeTestHarness` and `80.5 MB` with `-IncludeTestHarness`), `build/check-zip-tree.ps1` (read-only `$staging`, zero `DirectML.Debug.dll`/`.pdb`/`data\`/`models\onnx`, platform-neutral `LICENSE-MODELS.txt`), and AST syntax of `build/build-polyg2p.ps1` (live `build-polyg2p.ps1` cargo clone needs `git.exe` on CI/Windows host).
- [x] Verify CI `.github/workflows/build.yml` ffmpeg cache & `windows-latest` Release ZIP (`build-polyg2p.ps1` + `pack-zip.ps1` + `check-zip-tree.ps1`) on push: all 8 jobs passed on `Dev` (`f5e2dda`, run `53159438797`, 2027-01-01), and the CI Windows ZIP artifact also passed live verification on the Windows 10 VM.

---

### Phase 5 — Systematic Guardrail Tests (Prevent Regressions Permanently) — COMPLETED (2026-12-31)

> **Status: COMPLETED (2026-12-31).**
> - **Universal Layout & Overflow Suite (`Ui.Tests/UniversalLayoutOverflowTests.cs`):** Parameterized `[AvaloniaTheory]` across all 8 tabs, `FirstRunView`, all 4 banners solo & simultaneous in `MainWindow`, and `LicenceConfirmDialog`/`BlueTtsCloneDialog` at `900×700`, `720×520`, and `1280×800` with worst-case 109-speaker Piper, active download `ProgressBar`, `NON-COMMERCIAL use only`, and active `MeasurementDashboardPanel`, plus production fixes in `FirstRunView` `ComboBox` width, `MainWindow` 4-banner `ScrollViewer`, and modal dialog `Ui.ComputeDialogBounds` owner/screen clamping.
> - **Reflection-Free `Ui.Tests` Migration:** Eliminated all **391+** reflection occurrences (`GetPrivateField`, `InvokePrivateMethod`, `BindingFlags.NonPublic`, `.GetField(`, `.GetProperty(`, `.GetMethod(`) across 15 test files + `TestHelpers.cs` onto `AutomationProperties.Name` + concise `internal` accessors (`<= 600` LOC on all touched `Ui/` files), guarded permanently by `UiReflectionGuardrailTests.cs` (`LexFrame` `{...}` interpolation-aware comment stripper + `[GeneratedRegex]`).
> - **Parameterized 5-State Supertonic-Absent E2E Matrices:** `Daemon.Tests/SupertonicAbsentEngineMatrixTests.cs`, `SpeechD.Tests/SupertonicAbsentSpeechdMatrixTests.cs`, `Ui.Tests/SupertonicAbsentUiMatrixTests.cs`, and `Launcher.Tests/SupertonicAbsentLauncherMatrixTests.cs` proving startup, voice discovery, activation, multi-scope tuning, streaming benchmark + downloaded-only `MeasurementStateStore` (`NeedsMeasurement` on newly added 2nd voice, removal cleanup, cancel persistence, restart `in_progress` recovery), live tab-switch responsiveness, export/render, and `vst-speechd` with zero `models/onnx` or `models/voice_styles`.
> - **Architecture & Packaging CI Guardrails:** `Core.Tests/ArchitectureAndPackagingInvariantTests.cs` + `.github/workflows/build.yml` (`-m:1`) enforcing `Core` purity, `Onnx.Shared` zero-GPL boundary, `<VstOrtVersion>1.22.1</VstOrtVersion>`, `0` `RegexOptions.Compiled` under `src/`, and catalog/AUR/winget/metainfo/Flathub pin sync.
> - **Gate 1:** `3,397 / 3,397` Linux tests passed (`Core.Tests` 2,345, `Ctl.Tests` 12, `Daemon.Tests` 630, `SpeechD.Tests` 167, `Ui.Tests` 243), `0` warnings, `0` failures; `VibeSuperTonic.slnx` and `VibeSuperTonic.Engine x86` Release cross-builds passed with `0` warnings; `pack-tar.sh -v 0.4.0` (65M), `pack-appimage.sh -v 0.4.0` (60M), `smoke-test.sh`, `check-speechd-payload.sh`, `check-budgets.sh` (`vst-ctl` 7 ms, `vst-speechd` 10 ms), `check-version-sync.sh`, and `test-catalog-check-lib.py` all PASS with zero `build/__pycache__`.

**Goal:** Guarantee that layout clipping, Supertonic-absent breakage, and cross-platform/packaging drift can never silently ship again.

1. **Universal Linux UI Layout & Overflow Suite (`Ui.Tests`):**
   - Parameterized `[AvaloniaTheory]` across **all 8 tabs + `FirstRunView` + all 4 banners + modal dialogs** at `900×700`, `720×520` (simulating 1080p @ 150–200% DPI), and `1280×800`, populated with worst-case fixtures (109-speaker Piper, long voice IDs, `NON-COMMERCIAL use only`, active download bar, all 4 banners visible).
   - Automatically verifies every interactive control (`Button`, `ComboBox`, `TextBox`, `CheckBox`, `ProgressBar`) fits inside viewport bounds (`Width > 0`, `left >= 0`, `right <= viewportWidth`), has zero sibling overlaps, and no `TextWrapping.Wrap` `TextBlock` sits inside a horizontal `StackPanel`.
2. **Engine-Matrix & Supertonic-Absent E2E Suites (Linux + Windows):**
   - Parameterized tests for single-engine installs (`piper`-only, `kokoro`-only, `phonon`-only, `bluetts`-only, empty) covering startup, voice discovery, activation, tuning (`All voices` + engine/voice scope), benchmarking, status, export, and speechd listing with zero `models/onnx` present.
3. **Eliminate reflection-brittle UI tests:**
   - Progressively replace the 368 `GetPrivateField`/`InvokePrivateMethod` calls in `Ui.Tests` with ViewModel tests and `AutomationProperties.Name` / public command queries.
4. **Architecture & packaging invariants in CI:**
   - Automated check ensuring `Core` has zero `NativeLibrary`/`DllImport`/`LibraryImport` references, `Onnx.Shared` has zero `espeak`/GPL references, and all catalogs/manifests/version pins stay in sync across `Directory.Build.props`, `build/`, and `.github/workflows/`.

#### Windows-Only Runtime Verification Checklist (Phase 5)

The following runtime checks cannot execute on Linux and must be verified on Windows / `windows-latest`:

- [x] Run `dotnet test src/VibeSuperTonic.Core.Tests/VibeSuperTonic.Core.Tests.csproj` (`2,346 / 2,346` at Phase 5; `2,352 / 2,352` after #7 regex tests on Linux) and `src/VibeSuperTonic.Launcher.Tests/VibeSuperTonic.Launcher.Tests.csproj` (`141 / 141` on Windows 10 VM on 2027-01-01, including the new STA WinForms `PronunciationsTabRegexTests`, plus `SupertonicAbsentLauncherMatrixTests`, `Phase3LauncherResponsivenessAndMeasurementTests`, `Phase2WindowsBenchAndExportTests`, `RepairPlannerTests`, `Phase0DLauncherTests`, and `ArchitectureAndPackagingInvariantTests` — 0 warnings), along with live `winget validate` on the `1.28.0` `0.4.0` manifests and the CI-built `0.4.0` Windows ZIP.
- [x] Run full `.github/workflows/build.yml` CI matrix (`ubuntu-latest` + `windows-latest`, all 8 jobs) and `.github/workflows/flathub.yml` on clean runners after pushing (`build` run `53159438797` and `flathub` run `53154110169`, both green on `Dev`, 2027-01-01; bare-metal Windows DirectML GPU and interactive 100–200% DPI / UAC desktop checks remain open in Phases 2 and 3 above).
