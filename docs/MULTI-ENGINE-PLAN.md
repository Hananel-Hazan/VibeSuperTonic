# VibeSuperTonic Multi-Engine Expansion Plan (v2 — Audited)

Created: 2026-12-25. Audited against the live codebase (`VibeSuperTonic` v0.3.2) and grounded in local benchmarks on Intel Core i7-12800H (CPU, 4 intra-op threads, pinned `Microsoft.ML.OnnxRuntime 1.22.1`).

**Hard Non-Negotiable Constraints:**
- **Zero performance degradation** on existing Supertonic 3 and Piper synthesis, cold startup, idle RAM, and NativeAOT CLI startup.
- **Zero feature loss** across Linux (daemon, hotkeys, Reader, all 7 UI tabs, SpeechD/Orca, MPRIS2, Export, `vst-ctl`, Snap/Flatpak/AppImage/Tarball) and Windows (SAPI 5 x64 + x86, Control Panel, DirectML, MIT ZIP).
- **Zero bundled weights** in any package, zero sandbox widening (Snap/Flatpak), and zero orphan or scratch files left behind after any stage.

---

## 1. Measured Hardware Baseline (`ONNX Runtime 1.22.1`, CPU 4 Threads)

All four target engines loaded and synthesized cleanly on our pinned `1.22.1` runtime (kept to preserve 32-bit `win-x86` SAPI hosts per `VibeSuperTonic.Engine.csproj`):

| Engine | License | Languages | Disk Download | Clean CPU RAM (RSS) | Measured CPU Speed | Key Upgrade Over Supertonic 3 |
| --- | --- | --- | --- | --- | --- | --- |
| **Supertonic 3** *(current)* | OpenRAIL-M *(archived Jul 2026)* | 31 (no HE, no ZH) | 380 MB | 641 MB | 4.0x RT (12-step) / 9.1x RT (5-step) | Broad multilingual baseline, 10 voices |
| **Phonikud + Piper-VITS** | MIT (diacritizer) + CC BY-NC 4.0 (`shaul` voice) | Hebrew (`shaul`) | 61 MB voice + 294 MB Phonikud INT8 | 838 MB | **22.5x RT** (RTF 0.044) | First pure-C# unpointed Hebrew Piper-VITS voice; reuses `PiperSynthesizer` (no `espeak-ng`) |
| **Kokoro 82M (timestamped)** | Apache 2.0 | 8 (29 EN + ES/FR/HI/IT/PT + ZH/JA) | 311 MB FP32 / 88 MB INT8 | 704 MB FP32 / 215 MB INT8 | **4.2x RT** (FP32) / 1.6x RT (INT8) | Warm English, 55 voices, **exact per-word `durations` timing** |
| **Phonon 31M** | Apache 2.0 | English only (open weights) | 79 MB (37M INT8 + 42M FP32 Mimi) | **140 MB** | **20–22x RT** (~25 ms 1st block) | True streaming, ultra-low latency, 165+ voices, zero external G2P |
| **BlueTTS V3** | MIT + Apache 2.0 | 7 (HE, EN, ES, IT, DE, RU, YI) | 188 MB INT8 (+297 MB RenikudPlus INT8 for HE) | 475 MB EN / 1,271 MB EN+HE | **12–16x RT** (INT8) / 7–9.5x RT (FP32) | Natural EN + HE + inline mixed HE/EN, 15 voices, offline voice cloning |

*(MOSS-TTS-Nano was tested and rejected after severely mangling unpointed Hebrew in live listening.)*

---

## 2. Stages vs. Bulk Verdict

**Strictly staged — NEVER bulk.** Shipping 4 engines, a multi-engine core refactor, streaming DSP, Rust FFI, Flathub offline Cargo sources, and Windows SAPI 5 x86/x64 changes in one giant PR makes memory/audio/highlight regressions impossible to bisect and stalls user value until the hardest piece finishes.

Instead, build the **shared foundation once in Stages 0A + 0B**, prove the entire pipeline end-to-end with **Stage 1 (Phonikud Hebrew)**, then build **Stages 2–4** as cleanly isolated, file-disjoint vertical slices, finishing with **Stage 5 (Windows SAPI 5, full stress suite, and formal code audit)**. Every single stage leaves the repo green, shippable, and non-regressing.

---

## 3. Architectural Traps Caught by Codebase Audit (Baked Into Stages Below)

Every one of these real codebase hazards is addressed directly in the stage designs:

1. **Streaming DSP & Highlighting (`SpeechSession.cs:673-760`, `ChunkPostProcessor.cs:14-41`, `BoundaryScheduler.cs:48-51`):** Running stateless `Sonic`, resampler, and `EdgeSilence.Trim` per 640 ms Phonon block causes clicks every 640 ms and strips mid-sentence pauses; `BoundaryScheduler` throws on non-monotonic frames, and mid-sentence hotkey/MPRIS2 rate changes (`DaemonServer.cs:1987`) restart from offset 0 without progressive boundaries. -> Fixed via `StreamingChunkPostProcessor`, progressive monotonic boundaries, and streaming queue capacity `3`.
2. **`DiagnosticSynthesizer` Decorator Bypass (`Program.cs:384`, `DiagnosticSynthesizer.cs:25-68`):** Only implements `ISynthesizer` today (silently stripping Kokoro `WordTimings` and Phonon streaming!) and computes RTF against `_inner.SampleRate` instead of the chunk's actual rate. -> Fixed by putting `SynthesizeDetailed` on `ISynthesizer` and forwarding both `SynthesizeDetailed` and `IStreamingSynthesizer` through `DiagnosticSynthesizer`, `ProviderSwitchingSynthesizer`, and `EngineRegistry`.
3. **Kokoro `WordTiming` Drift Under DSP (`EdgeSilence.cs:58-60`, `PitchShift.cs:63-105`):** Front silence trimming, Sonic time-stretch, and mixed-rate resampling (24 kHz -> 44.1 kHz = 1.84x) shift every raw Kokoro timestamp unless remapped. -> Fixed by returning `(Pcm, TrimmedLeadSamples, TrimmedLength)` from `EdgeSilence` and transforming `WordTiming[]` inside `ChunkPostProcessor.Process` before `BoundaryPlanner`.
4. **2-Engine Hardcoding Landmines (`VoiceId.cs:143`, `HostConfig.cs:697-703`, `DaemonServer.Render.cs:128-133`, `EngineRoutingSynthesizer.cs:710-751`):**
   - `VoiceId.MayBePiper => Engine != VoiceEngine.Supertonic` would misroute Kokoro, Phonon, and BlueTTS to Piper! Fix to `Engine is VoiceEngine.Unspecified or VoiceEngine.Piper`.
   - `HostConfig.SampleRateHint` and `DaemonServer.Render` hardcode `44100` for non-Piper voices -> **1.84x chipmunk audio** on 24 kHz Kokoro/Phonon! Fix via per-engine rate metadata.
   - `EngineRoutingSynthesizer` loads ONNX models *inside* `lock (_gate)`, freezing all daemon IPC/SpeechD calls. Move session creation outside `_gate` with per-engine load deduplication.
5. **Supertonic-Only Onboarding & SpeechD Gatekeepers (`DaemonServer.cs:1394, 2075`, `MainWindow.cs:359`, `FirstRunView.cs`, `build/speechd-install.sh:136-143`):** Currently block speaking, benchmarking, onboarding, and SpeechD install if OpenRAIL-M `models/onnx` is absent. Upgrade all four so users can run purely on Apache-2.0/MIT engines.
6. **Kokoro `zh`/`ja` vs `espeak-ng` (`build/build-espeak.sh:295-313`, `build/check-speechd-payload.sh:158-164`):** Kokoro does NOT use `espeak-ng` for Chinese or Japanese, AND `check-speechd-payload.sh` asserts `ja` is absent from `espeak-ng-data`. Use `EspeakPhonemizer` only for the 6 espeak-backed Kokoro languages (`en`, `es`, `fr`, `hi`, `it`, `pt-br`), and handle `zh`/`ja` via explicit downloaded C# pinyin/lexicon tables (or mark `zh`/`ja` gated on those tables; never add `ja` to `espeak-ng-data`).
7. **Phonikud Hebrew Calibration & UI Sample Failure (`PiperRate.cs:239-241`, `VoicesTab.cs:531`, `TuneTab.cs:1303`, `PiperVoiceConfig.cs:121-144`, `build/check-piper-catalog.py:85,113`, `pack-tar.sh:595-630`):** Hardcoded English probe/sample text fails on Hebrew-only Phonikud voices, and catalog/packer checks reject `phoneme_type != "espeak"`. Fix with language-keyed probe/sample strings and explicit `"phonikud"` support in config, catalog checker, and packer.
8. **BlueTTS Inline `<en>` Tag Breakage (`SentenceChunker.cs`, `BoundaryPlanner.cs`):** Injecting `<en>...</en>` in `DaemonServer` breaks chunking mid-tag and highlights `"en"` as a word. Instead, coalesce adjacent `Hebr`+`Latn` runs mapped to the same BlueTTS voice into one plain-text `SpeechUtteranceRun` with `AllowInlineCodeSwitch = true` and handle Latin spans strictly inside `BlueTtsSynthesizer`.
9. **Hebrew Word Boundaries, RTL Reader & Localized Cleanup (`BoundaryPlanner.cs:41-42`, `ReaderTab.cs:64-70, 514-531`, `SpeechTextCleaner.cs:151-397`, `SynthTextPipeline.cs:51`):** `char.IsLetterOrDigit` returns `false` for Hebrew niqqud (`NonSpacingMark`), geresh (`\u05F3`), and gershayim (`\u05F4`), shattering pointed Hebrew and acronyms (`צה״ל`); `ReaderTab` lacks RTL `FlowDirection`; `SpeechTextCleaner` hardcodes English labels (`"URL link"`). Fix all three in Stage 0A/0B.
10. **Packaging & `.optcache/` Discipline (`build/flatpak/*.yml.in`, `build/pack-tar.sh:790-818`, `build/check-budgets.sh`):**
    - `OptimizedGraphCache` duplicates weights on disk (+1.2 GB across 6 engines) and can corrupt split `.onnx_data` models (Phonon). Move all cached graphs into bounded `models/.optcache/` (512 MB LRU, purged on `voice remove`), gated per engine on measured speedup + external-data safety.
    - Flathub builds 100% offline: Stage 4 (`polyg2p` Rust FFI) requires `org.freedesktop.Sdk.Extension.rust-stable` + offline `build/flatpak/cargo-sources.json`, `GLIBC <= 2.34` verification (`objdump -T`), `Apache-2.0` + `LICENSE-POLYG2P.txt` across Snap/Flatpak/Tarball/AppImage/Windows ZIP, and both `x64` + `x86` `polyg2p.dll` on Windows.
11. **Windows `SapiEngine` Static-Ctor Preload & 44.1 kHz Hardcoding (`SapiEngine.cs:24-28, 74-95, 223-227`):** Eagerly loading Supertonic (641 MB) in `static SapiEngine()` causes 32-bit `win-x86` OOM even when the user chose Phonon or Kokoro INT8! Move preload to `SetObjectToken` for the chosen engine only, read negotiated `pWaveFormatEx.nSamplesPerSec` dynamically, and extract shared ORT code into `src/VibeSuperTonic.Onnx.Shared/` compiled into both Linux `Onnx.Ort` and Windows `Engine` (`#if ORT_DIRECTML`).

---

## 4. Detailed Staged Roadmap

### Stage 0A — Core Contracts, Shared DSP/Text Upgrades & `Onnx.Shared` Extraction — **DONE** (2026-12-25)
*Target: Zero NuGet deps added to `Core`; 100% existing tests green.*
- **Identity & Options (`Core/Synthesis/`):**
  - Add `Kokoro`, `Phonon`, `BlueTts` to `VoiceEngine`; update `VoiceId` parsing/formatting and fix `MayBePiper` (`VoiceId.cs:143`).
  - Add sealed `KokoroOptions`, `PhononOptions`, `BlueTtsOptions` (with `AllowInlineCodeSwitch`) to `SynthesisOptions.cs`; add `PhonemeType` to `PiperVoiceConfig`.
  - Add `WordTiming`, `SynthesisResult(short[] Pcm, int SampleRate, IReadOnlyList<WordTiming>? WordTimings)`, default `SynthesizeDetailed(...)` on `ISynthesizer`, and `IStreamingSynthesizer` (`IAsyncEnumerable<StreamingAudioBlock>`).
- **Audio DSP & Speedups (`Core/Audio/`):**
  - Upgrade `AudioBuffer.FloatToPcm16`, `SpeechRate.ApplyGain`, `EdgeSilence.Quiet`, and `PiperSynthesizer.Normalize` with `.NET 10` built-in `System.Numerics.Tensors.TensorPrimitives` / `Vector<float>` (4–8x faster, zero NuGet deps).
  - Return `(Pcm, TrimmedLeadSamples, TrimmedLength)` from `EdgeSilence` (`FindBounds` zero-copy `ReadOnlySpan<short>` into `TimeStretch`/`Resample` to eliminate 1–2 LOH array allocations per chunk).
  - Upgrade `PitchShift.Resample` (`PitchShift.cs:117-128`) from 2-tap linear to 4-tap Catmull-Rom cubic interpolation to eliminate aliasing across 22.05 / 24 / 44.1 kHz mixed-engine utterances.
  - Transform `WordTiming[]` cleanly inside `ChunkPostProcessor.Process` across lead trim, Sonic stretch, and resampling (`newFrame = clamp(round((raw - lead) * postLen / trimmedLen), 0, postLen)`).
  - Add `StreamingChunkPostProcessor` (persistent `Sonic` + stateful resampler + lead-only-on-block-0 + trailing-margin holdback until EOS) to guarantee click-free 640 ms Phonon streaming.
- **Hebrew, Text & Tokenizers (`Core/Text/`):**
  - Fix `BoundaryPlanner.IsWordChar` for Hebrew niqqud (`NonSpacingMark`), geresh (`\u05F3`), gershayim (`\u05F4`), and intra-word `"`; support exact `WordTiming[]` in `BoundaryPlanner.PlanChunk`.
  - Pass `language` into `SpeechTextCleaner.Clean` (`SynthTextPipeline.cs:51`) and localize spoken labels (`he`, `en`, etc.).
  - Add Yiddish (`yi`, script `Hebr`) to `ScriptDetector.Languages`.
  - Add pure-C# `UnigramTokenizer` (with `<0xXX>` byte fallback), `WordPieceTokenizer`, and `SpeechNumberNormalizer` (offset-mapped currency/percentage/version/unit cleanup).
- **Settings & Shared ORT (`Core/Settings/`, `src/VibeSuperTonic.Onnx.Shared/`):**
  - Bump `SettingsSchema` (`v9 -> v10`, additive only); replace binary `piper`/`supertonic` branching in `SettingsScope`, `ScopedFields`, `KnobRanges`, `SettingsReset`, and `VoicePicker` with a per-engine capability descriptor (handling Phonon's DSP-only speed scaling, Kokoro native speed, BlueTTS steps/CFG, and precision overrides). Fix `SettingsScope.KeyFor` so only `Supertonic` stays bare.
  - Extract `OrtDrainGate`, `OrtProviders`, `OrtSessionFactory`, and bounded 512 MB LRU `models/.optcache/` manager into `src/VibeSuperTonic.Onnx.Shared/` (compile-included by both Linux `Onnx.Ort` and Windows `Engine`).

### Stage 0B — Multi-Engine `EngineRegistry`, Streaming `SpeechSession` & Full Feature Wiring — **DONE** (2026-12-25)
*Target: Full multi-engine plumbing across Daemon, UI, SpeechD, MPRIS2, Export, and Benchmarks with zero regression on Supertonic 3 and Piper.*
- **`Daemon/EngineRegistry.cs` (replaces hardcoded 2-engine `EngineRoutingSynthesizer`):**
  - Pluggable `IEngineProvider` registry keyed by `VoiceEngine`, preserving exact `EngineLease` pin/retire/dispose-off-gate semantics.
  - Load ONNX sessions **outside `_gate`** with per-engine load deduplication (`SemaphoreSlim` barrier) so lazy loading never stalls IPC or SpeechD.
  - RAM-budgeted LRU eviction (`MaxResidentModelMb`: default 1,500 MB on 64-bit, 750 MB on 32-bit x86) + context-aware idle unload (`IdleUnloadSeconds = 300`, suppressed for 10 min after any `Request.ClientKindSpeechd` activity).
  - O(1) cached voice-store discovery keyed on directory `LastWriteTimeUtc` + explicit `Invalidate()` on install/remove.
- **Decorator, Session & Benchmark Fixes:**
  - Forward `SynthesizeDetailed` and `IStreamingSynthesizer` through `DiagnosticSynthesizer` (fixing mixed-rate RTF using returned `SampleRate` + tracking TTFB) and `ProviderSwitchingSynthesizer`.
  - Upgrade `SpeechSession`: use `SynthesisResult.WordTimings` when present; add streaming block consumption (`BlockingCollection` capacity `3`, `StreamingChunkPostProcessor`, progressive monotonic `WordBoundary` scheduling so hotkeys/MPRIS2 rate changes resume at the active word).
  - Generalize `BenchmarkStore` keys to `(MachineId, VoiceEngine, Precision, ModelFingerprint)` and fix `DaemonServer.cs:1394` (`BenchmarkAsync`) + `HostConfig.cs:934` (`BenchmarkVoiceFor`).
- **Existing Features Upgraded (`HostConfig`, `DaemonServer`, `SpeechD`, `Ui`, `Ctl`):**
  - Fix `HostConfig.SampleRateHint`, `IsVoiceInstalled`, `ChooseUnmappedVoice`, `ResolveFallbackVoice`, `LanguageForVoice`, `DaemonServer.Render` `fallbackRate` + multi-run engine pinning, and `CheckModelsReadyLocked` (allow any installed engine without requiring Supertonic).
  - `Ui`: `FirstRunView` allows skipping OpenRAIL-M to pick an Apache-2.0/MIT engine; `VoicesTab` grouped by engine with on-demand per-voice installs, license modals, size/RAM badges, and language-appropriate Sample text; `TuneTab` capability-driven knobs + localized Save & Test text; `ReaderTab` RTL `FlowDirection` + shared `BoundaryPlanner.IsWordChar` + RTL arrow navigation; `StatusTab` engine/RAM/precision telemetry; `ExportTab` engine-grouped installed-voice picker.
  - `SpeechD`: `InstalledVoices` + `VoiceList` scan all engines (installed voices only) with accurate language/gender metadata; update `build/speechd-install.sh:136` `count_voices`.
  - **Gate:** Zero-regression benchmark check (Supertonic 3 & Piper RTF/TTFB <= +2%, cold daemon RSS <= +3 MB, `vst-ctl --version` <= floor + 35 ms).

### Stage 1 — Phonikud + Piper-VITS (Hebrew) & Pre-Swarm Audit — **DONE** (2026-12-25)
*Proves the entire Stage 0 stack end-to-end with lowest risk, ships pure-C# unpointed Hebrew, and clears the mandatory Pre-Swarm Audit & Fix Gate.*
- Implemented `Core/Synthesis/Piper/PhonikudG2p.cs` (clean-room MIT Hebrew number speller + CC BY 4.0 attribution to `thewh1teagle/phonikud` carried into `LICENSE`, `LICENSE-PHONEMIZER.txt`, and `INSTALL.txt`) and `Onnx.Shared/Piper/PhonikudPhonemizer.cs` (`IPhonemizer`, pure C#, compiled into Linux `Onnx.Ort` and Windows `Engine`) using `WordPieceTokenizer` + `phonikud-1.0.int8.onnx` (MIT, 294 MB, lazy-loaded, `OrtDrainGate`-guarded, `ORT_ENABLE_BASIC` pinned to avoid ORT 1.22.1 INT8 BERT fusion drift, LRU and idle-unloadable).
- Updated `PiperVoiceConfig`, `PiperSynthesizer`, `PiperCalibrator` (language-keyed `ProbeText` with Hebrew pangram), `PiperCatalog` / `PiperVoiceInstaller`, `EngineRegistry`, `DaemonServer.Voices`, `HostConfig`, `VoicesTab` (dynamic tier filter + Hebrew Sample), `TuneTab` (Hebrew Save & Test), `piper-voices.json`, `build/gen-piper-catalog.py`, `build/check-piper-catalog.py`, `build/pack-tar.sh`, and `build/build-espeak.sh` to support `phoneme_type: "phonikud"` without invoking `espeak-ng`.
- Added `he_IL-shaul-phonikud` (60.6 MB, upstream `Phonikud/phonikud-tts-checkpoints/shaul.onnx` — **CC BY-NC 4.0**, marked `"class": "nc"` per Policy C / Trap 7) + shared `phonikud-1.0.int8.onnx` (MIT) & `tokenizer.json` dependency (pinned commit SHAs + verified SHA-256 + mirrors) to `piper-voices.json`.
- **Pre-Swarm Independent Read-Only Audit & Fix Gate — DONE (3 rounds, 0 HIGH / 0 MEDIUM remaining):** Resolved all confirmed findings across Round 1 (2 HIGH, 9 MEDIUM, 13 LOW) and Round 2 (1 HIGH, 2 MEDIUM, 1 LOW) plus follow-up edge cases with fail-before / pass-after tests; Round 3 independent read-only audit confirmed **0 HIGH, 0 MEDIUM** remaining.
- **Final Stage 1 Exit Gate — DONE:**
  - Zero-warning Release clean builds: Linux (`VibeSuperTonic.linux.slnx`, 0 warnings, 0 errors) and Windows compile checks (`VibeSuperTonic.slnx`, `Engine` x64, `Engine` x86 — 0 warnings, 0 errors).
  - Full Linux test suite (`dotnet test VibeSuperTonic.linux.slnx -c Release -m:1`): **2,906 / 2,906 passed** (Core 2,134, Daemon 445, SpeechD 154, Ui 173).
  - Parity: `spike/phonikud-parity/` **200/200** Hebrew sentences identical to Python `phonikud` + `phonikud_onnx` (**5/5** offline and **6/6** live-ONNX sabotages caught under `--negative-control`) + live Hebrew synthesis & 7-point monotonic calibration.
  - Packaging & budgets (`build/pack-tar.sh` + `build/check-budgets.sh`): all 12 assertions + `check-speechd-payload.sh` green; archive **62M** (budget 75 MiB), `espeak/` **14M** (budget 18 MiB), `vst-ctl` **11 ms** / `vst-speechd` **7 ms** (fork/exec floor 5 ms, budget 40 ms), glibc floor **2.34**.
  - Zero-regression vs shipped `v0.3.2` tarball (isolated side-by-side): cold bind **99.7 ms** vs 104.6 ms (**-4.9 ms**, `< 100 ms`), cold idle RSS **70.23 MB** vs 69.34 MB (**+0.90 MB**, `<= +3 MB`), paired ABBA warm synthesis (`n=10`): Supertonic 3 median paired RTF delta **-1.81%** (faster), Piper (`en_US-bryce-medium`) median paired RTF delta **-2.26%** (faster).

### Stage 2 — Kokoro 82M Timestamped (8 Languages + Exact Word Highlighting) — **DONE** (2026-12-26)
*Executed in parallel with Stage 3 after Stage 1 landed.*
- Implemented `Onnx.Shared/Kokoro/KokoroSynthesizer.cs` (single timestamped ONNX file, 24 kHz, 510-token chunking, dynamic `durations` -> exact `WordTiming[]` mapped across sub-chunks and `SilenceSeconds`, `OrtDrainGate` + `RunOptions.Terminate` + bounded `.optcache`, Apache 2.0, zero `VibeSuperTonic.Piper` ref, compiles clean on Linux & Windows `ORT_DIRECTML`).
- Default **FP32** (`model.onnx`, 325.5 MB, 64-bit) and optional **INT8** (`model_quantized.onnx`, 92.4 MB, 32-bit x86 / low-RAM) with precision-keyed resident slots (`kokoro:fp32` / `kokoro:int8`) in `KokoroVoiceStore` + `KokoroEngineProvider`.
- **Phonemizers:**
  - Linux: `Onnx.Ort/KokoroEspeakPhonemizer.cs` wrapping `EspeakPhonemizer` strictly for the 6 espeak-backed languages (`en-us`, `en-gb`, `es`, `fr-fr`, `hi`, `it`, `pt-br`; `hi_dict` present, hard guard rejecting `zh`/`ja` so `ja` never enters `espeak-ng-data`).
  - Pure-C# `Core/Synthesis/Kokoro/KokoroDictPhonemizer.cs` (Apache-2.0 `hexgrad/misaki` EN lexicons) + `KokoroCjkDictPhonemizer.cs` (MIT `mozillazg/pinyin-data` + `phrase-pinyin-data` for `zh`; MIT `davidluzgouveia/kanji-data` for `ja`) + `KokoroCompositePhonemizer.cs` with live on-disk `(exists, length, mtime)` reload/unload and `Invalidate()`.
- On-demand per-voice `.bin` catalog & installer (`kokoro-voices.json`, `build/gen-kokoro-catalog.py`, `build/check-kokoro-catalog.py`, `KokoroCatalog`, `KokoroVoiceInstaller` — 54 named v1.0 voices: 41 espeak + 13 cjk-dict, 2 models, 4 permissive lexicons, all SHA-256 pinned, orphan-pruning on failed first install, shared weight + `.optcache` reclamation on last voice removal).
- **Parity & Live Verification:** `spike/kokoro-parity/` **150/150** full (**130/130** offline espeak-only) identical to upstream `misaki` + **5/5** `--negative-control` sabotages caught; live FP32 (RTF 0.304, +0 sample duration error, 0.0000 ms DSP WordTiming drift under `TrimLeadingSilence` + `+3st` pitch + `1.4x` stretch + `24k -> 44.1k` resample, >510-tok 65.3 s / 180 timings) and live INT8 (RTF 0.524, 0.0000 ms drift).

### Stage 3 — Phonon 31M Streaming (165+ English Voices, ~25 ms First Audio) — **DONE** (2026-12-26)
*Executed in parallel with Stage 2 after Stage 1 landed.*
- Implemented `Onnx.Shared/Phonon/PhononSynthesizer.cs` (`ISynthesizer`, `IStreamingSynthesizer`, 24 kHz, `#if ORT_DIRECTML`-clean, zero `VibeSuperTonic.Piper` ref), `PhononKvSlab.cs`, and `PhononVoicePrefixCache.cs`:
  - Loads `onnx-community/phonon-31m-en-ONNX` (`model_int8.onnx` + `.onnx_data`, `mimi_decoder.onnx` + `.onnx_data`, `tokenizer.json`, optional FP32 `model.onnx` + `.onnx_data`, Apache 2.0) + `UnigramTokenizer` + `SpeechNumberNormalizer`, with external-data `.optcache` bypass and precision-tagged `CacheOwnerTag`.
  - **Three production optimizations:** (1) pre-allocated ping-pong zero-copy pinned `OrtValue` KV slab (`ActiveOrtValueCount == 0` under 100x mid-step cancel storm), (2) bounded 8-voice LRU cached 125-frame voice-prompt KV prefix with automatic fallback to full prefill on mismatch, and (3) 2-stage overlapped LM -> Mimi `Channel` decoding with 32-frame causal sliding context (~640 ms blocks, click-free seams).
  - Routes 100% of user speed adjustment through Sonic `StreamingChunkPostProcessor`, enforces `eos_logits > 4.0` + `max_frames` cap, and ships 166 Apache-2.0 voices + 2 shared packs in `phonon-voices.json` (`build/gen-phonon-catalog.py`, `build/check-phonon-catalog.py`, `PhononCatalog`, `PhononVoiceInstaller`, `PhononVoiceStore`, `PhononEngineProvider`).
- **Parity & Live Verification:** `spike/phonon-parity/` **50/50** offline normalizer + **50/50** live tokenizer + **5/5** offline & **5/5** live sabotages caught; live `temperature=0` **8/8** bit-exact **999.00 dB SNR** vs Python ORT 1.22.1 (INT8 15.9x–20.9x RT, FP32 9.4x–12.9x RT); 2-stage streaming vs batch **4/4** **999.00 dB SNR** & **0 LSB** seam error (TTFB 39.0–58.4 ms, 8 overlapped decodes); FP32 cached KV prefix **999.00 dB SNR** + fallback verified; click-free 640 ms Sonic+44.1k seams and mid-block Pause/Resume/Rate/20x Cancel stress tests pass.
- **Stage 2 & 3 Shared Integration, Independent Audit & Exit Gate — DONE (2026-12-26):**
  - Coordinator wired `Program.cs` (zero eager startup cost), `HostConfig`, `EngineRegistry` (per-voice shared-slot pin/active tracking & warm-slot preservation), `DaemonServer.Voices` (`voices`/`voice install`/`voice remove` + `.optcache` purge), `SpeechD/InstalledVoices` + `build/speechd-install.sh` (partial-Phonon gating), `Ui` (`VoicesTab`, `TuneTab`, `MainWindow`, `AboutTab`, `VoiceDownloadTracker`), `Ctl`, `pack-tar.sh`, `build-espeak.sh`, `pack-zip.ps1`, `check-zip-tree.ps1`, `.github/workflows/build.yml` & `flathub.yml`, and `LICENSE`.
  - Independent read-only audit (`auditor`): Round 1 found **2 HIGH, 5 MEDIUM, 5 LOW**; all 12 resolved with fail-before -> pass-after tests; Round 2 **APPROVED (0 HIGH, 0 MEDIUM)** plus 2 minor polish items landed.
  - Final Release builds: Linux (`VibeSuperTonic.linux.slnx`, 0w/0e) + all Windows targets (`Engine` win-x64 & win-x86, `Launcher`, `RenderHost`, `TestHarness`, `Launcher.Tests` — all 0w/0e).
  - Full Linux test suite (`dotnet test VibeSuperTonic.linux.slnx -c Release -m:1`): **2,962 / 2,962 passed** (Core 2,166, Daemon 466 incl. 5-engine mixed-run integration tests, SpeechD 155, Ui 175).
  - All 3 catalog validators (`piper`: 66, `kokoro`: 54, `phonon`: 166) and all 4 `--negative-control` parity spikes pass.
  - Packaging & budgets (`build/pack-tar.sh` + `check-budgets.sh` + `check-speechd-payload.sh`): archive **62M** (budget 75 MiB, zero growth vs `v0.3.2`), `espeak/` **14M** (budget 18 MiB, 35 voices incl. 6 Kokoro espeak langs, `ja` absent), `vst-ctl` **6 ms** / `vst-speechd` **8 ms** (floor 6 ms, budget 41 ms), glibc floor **2.34**, zero bundled weights.
  - Isolated side-by-side zero-regression vs shipped `v0.3.2` tarball: cold idle RSS **73.59 MB** vs 72.21 MB (**+1.39 MB**, `<= +3 MB`); paired ABBA warm synthesis (`n=10`): Supertonic 3 (`M1`) RTF **-1.27%** / TTFB **-1.34%**, Piper (`en_US-ryan-medium`) RTF **-16.43%** / TTFB **-16.64%** (all well within `<= +2%`).

### Stage 4 — BlueTTS V3 (`polyg2p` Rust FFI + `RenikudPlus` + Voice Cloning) — **DONE** (2026-12-26)
*Dedicated stage due to cross-cutting Rust FFI, Flathub offline build, and bilingual HE/EN frontend.*
- **Rust C-ABI `polyg2p` (`build/polyg2p-ffi/` + `build/build-polyg2p.sh`):**
  - Pinned `maxmelichov/polyg2p` commit `cbb613499adcda2d3039861c7d347c902e60fbd0` + `Cargo.lock` (Apache-2.0, zero GPL/eSpeak). Exposed 4 C functions (`polyg2p_create`, `polyg2p_phonemize`, `polyg2p_free_string`, `polyg2p_destroy`) wrapped in `SafeHandle` (`Polyg2pSafeHandle` / `Polyg2pLibrary`) with `panic = "unwind"` + `catch_unwind` FFI guards (corrupt/truncated data files return `NULL` cleanly instead of `SIGABRT`), rules-only `de`/`it` (never loads CC-BY-SA `de.lex`/`it.lex`), and shared `Arc<en::English>` with `russian()`.
  - Built stripped `libpolyg2p.so`: **2,946,304 bytes (2.81 MiB <= 4 MiB)**, **GLIBC 2.33 (<= 2.34)** verified with `objdump -T`, clean system-only `NEEDED` libs.
  - Added `POLYG2P_BUDGET_MIB=4` to `build/check-budgets.sh` + 2 sabotage checks in `build/budget-sabotage.sh` (**7/7** caught), shipped `LICENSE-POLYG2P.txt` and `bluetts-voices.json`, updated Flathub (`org.freedesktop.Sdk.Extension.rust-stable//26.08` + offline `build/flatpak/cargo-sources.json` verified 16/16 against `Cargo.lock`), Snap (`Apache-2.0`, confinement untouched), CI workflows, and Windows packaging scripts.
- **Hebrew `RenikudPlus` & `HebrewTextNormalizer`:**
  - Implemented pure-C# `Onnx.Shared/BlueTts/RenikudPlusPhonemizer.cs` (CC BY 4.0 / Apache-2.0 attribution; `ORT_ENABLE_BASIC` default matching Stage 1 `PhonikudPhonemizer` to avoid ORT dynamic-INT8 fusion drift; zero eager startup cost; lazy-loaded on first Hebrew utterance; LRU/idle-unloadable) and `Core/Text/HebrewTextNormalizer.cs` (O(N) non-backtracking protected Latin spans, proclitics, dates, times, currency, %, ratios, phones, acronyms, phonetic geresh).
- **`BlueTtsSynthesizer`, Catalog, Installer, Store, Provider & Stage 4B Voice Cloning:**
  - Implemented `Onnx.Shared/BlueTts/BlueTtsSynthesizer.cs` (44.1 kHz, `#if ORT_DIRECTML`-clean, zero `VibeSuperTonic.Piper` ref, off-lock `_loadGate` + `OrtDrainGate` + `RunOptions.Terminate` + bounded `.optcache`, 4 graphs with INT8 default / optional FP32, 15 voices with calibrated `speed_scale[lang]`, inline HE+EN code-switching without mutating `SentenceChunker` / `TextOffsetMap` / `BoundaryPlanner`).
  - Shipped `bluetts-voices.json` (`build/gen-bluetts-catalog.py`, `build/check-bluetts-catalog.py`, `BlueTtsCatalog`, `BlueTtsVoiceInstaller`, `BlueTtsVoiceStore`, `BlueTtsEngineProvider` — 15 built-in OpenRAIL-M voices + 4 shared packs, Apache-2.0/BSD `polyg2p_data_nolex/` only, zero CC-BY-SA).
  - Implemented Stage 4B opt-in offline voice cloning (`Onnx.Shared/BlueTts/BlueTtsVoiceCloner.cs`, Linux `O_NONBLOCK` + `statx` `S_ISREG` guard, pure-C# 16/24/32 PCM + IEEE float WAV reader, exact Kaiser-windowed sinc resampler with O(1) coprime fallback, cosine `1.0000000` @ 44.1 kHz / `0.99976` @ 24 kHz vs Python `blue_onnx`) wired through `RequestVerb.VoiceClone`, `vst-ctl voice clone`, and `VoicesTab`.
- **Parity, Independent Audit & Final Stage 4 Exit Gate — DONE (2026-12-26):**
  - Independent read-only audit (`research` subagent): Pass 1 found **5 HIGH, 9 MEDIUM, 6 LOW**; Pass 2 found **0 HIGH, 2 MEDIUM, 5 LOW**; Pass 3 verified **0 HIGH, 0 MEDIUM, 0 LOW** remaining with fail-before / pass-after regression tests.
  - Final Release builds: Linux (`VibeSuperTonic.linux.slnx --no-incremental`, 0w/0e) + all 6 Windows targets (`Engine` win-x64 & win-x86, `Launcher`, `RenderHost`, `TestHarness`, `Launcher.Tests` — all 0w/0e).
  - Full Linux test suite (`dotnet test VibeSuperTonic.linux.slnx -c Release -m:1`): **2,997 / 2,997 passed** (Core 2,183 incl. 16-thread `polyg2p` `SafeHandle` stress/fuzz/dispose-race, Daemon 480 incl. mixed 22.05/24/44.1 kHz & FIFO/coprime/cloner tests, SpeechD 156, Ui 178).
  - All 4 catalog validators (`piper`: 66, `kokoro`: 54, `phonon`: 166, `bluetts`: 15 + 4 packs, zero CC-BY-SA) and all 5 `--negative-control` parity spikes pass (`bluetts-parity`: 5/5 sabotages, 100/100 EN, 12/12 extra, 100/100 HE offline, 30/30 mixed offline, 100/100 `ExactMap`+`ParseNiqqud` decoder parity, 99.95% live HE char agreement across ORT 1.22.1/1.29.0 with 0 raw-HE leaks, live 44.1 kHz EN 13.6x RT / HE 10.7x RT / HE+EN 12.2x RT, Stage 4B clone PASS, `RenikudPlus` LRU unload/reload PASS).
  - Packaging & budgets (`build/pack-tar.sh` + `check-budgets.sh` + `budget-sabotage.sh` + `check-speechd-payload.sh` + `smoke-test.sh`): archive **64M** (budget 75 MiB), `espeak/` **14M** (`ja` absent), `polyg2p/` **2.9M** (budget 4 MiB, GLIBC 2.33), `vst-ctl` **6 ms** / `vst-speechd` **8 ms** (floor 5 ms, budget 40 ms), **7/7** budget sabotages caught, smoke test PASS.
  - Isolated side-by-side zero-regression vs shipped `v0.3.2` tarball: cold idle RSS **70.27 MB** vs 68.28 MB (**+1.99 MB**, `<= +3 MB`); paired ABBA warm synthesis (`n=10`): Supertonic 3 (`M1`) RTF **+0.26%** / wall **+0.26%**, Piper (`en_US-ryan-medium`) RTF **-2.49%** / wall **-3.09%** (all well within `<= +2%`).

### Stage 5 — Windows SAPI 5 Convergence, Stress Testing & Formal Code Audit — **DONE** (2026-12-26; Windows 10 VM runtime pass checklist ready)
- **Windows SAPI 5 (`VibeSuperTonic.Engine`, `VibeSuperTonic.Launcher`, `build/pack-zip.ps1`):**
  - Removed eager static-ctor Supertonic preload; `SetObjectToken` preloads only the active voice's engine via unified `WindowsEngineManager` (`src/VibeSuperTonic.Engine/Synth/WindowsEngineManager.cs`).
  - Dynamic output sample-rate negotiation (`SapiEngine.GetOutputFormat` keeps each voice's native sample rate as quality floor and upsamples cleanly via `ChunkPostProcessor` / `StreamingChunkPostProcessor`).
  - Shared `src/VibeSuperTonic.Onnx.Shared/` (including `PiperSynthesizer`) compiled into `VibeSuperTonic.Engine` (`#if ORT_DIRECTML`), giving all 5 pure-MIT/Apache/OpenRAIL-M Windows engines shared DirectML probing, eager DML init fallback, TDR device-loss recovery, CPU retry, hang watchdog, deferred streaming disposal, and bounded 512 MB LRU `models/.optcache/`.
  - Enforced 32-bit `win-x86` single-active-engine eviction with `_x86LoadGate` serialization, synchronous native disposal (`DisposeSync` / `UnloadSharedSync`), and `< 750 MB` working-set cap, plus 15s-throttled idle-unload sweep driven from `TelemetryWriter`.
  - Unified `SapiEngine` word boundaries onto `BoundaryPlanner.PlanChunk` (exact Kokoro timestamps + Phonon streaming progressive boundaries on Windows SAPI).
  - Added `build/build-polyg2p.ps1` (`x86_64-pc-windows-msvc` + `i686-pc-windows-msvc`, pinned commit `cbb613499adcda2d3039861c7d347c902e60fbd0`, PE header + 4 C-ABI export checks + live P/Invoke probe), updated `build/pack-zip.ps1`, `build/check-zip-tree.ps1`, `.github/workflows/build.yml`, and `.github/workflows/release.yml` (100% MIT + Apache-2.0 Windows ZIP, zero `espeak-ng`, zero bundled weights).
  - Upgraded `EngineSettings` (schema v10 sparse `PerEngine` + qualified `PerVoice`), Control Panel Voice Manager (`VoicesTab`), capability-driven `TuneTab` / `ExportTab` / `BenchmarkTab` / `MachineSweepPanel` / `AdvancedTab` / `StatusTab` / `AboutTab`, dynamic SAPI5 + OneCore registration (`x64` + `x86`, accurate hex LCIDs `40D`/`804`/`411`/`409`/`809`, stale-token pruning, clean `--unregister`), `RenderHost`, `TestHarness` (`Stress13_MultiEngineAnd32BitWorkingSet`), and `MultiEngineLauncherTests`.
  - Live Windows 10 VM runtime checks consolidated into the standalone one-sweep agent plan [docs/WINDOWS-VM-SWEEP-PLAN.md](WINDOWS-VM-SWEEP-PLAN.md) (to be executed in one pass on the Windows 10 VM).
- **Verified Stage 5 Exit Results:**
  - Clean `--no-incremental` Release builds: **0 warnings, 0 errors** across Linux (`VibeSuperTonic.linux.slnx`, 27 projects) AND all 6 Windows targets (`Engine` `win-x64` + `win-x86`, `Launcher`, `Launcher.Tests`, `RenderHost`, `TestHarness`).
  - Full Linux test suite (`-m:1`): **3,004 / 3,004 passed** (`Core.Tests` 2,184, `Daemon.Tests` 486 including all 6 mandatory `MultiEngineStressTests`, `SpeechD.Tests` 156, `Ui.Tests` 178).
  - Independent read-only static code audit (3 rounds): **26 findings** across rounds (5 HIGH, 13 MEDIUM, 8 LOW) all fixed with fail-before / pass-after regression tests; final Round-3 verdict **0 HIGH, 0 MEDIUM, 0 LOW**.
  - Extended `spike/daemon-stress/rss-budget.py` (multi-engine churn `M1` + `piper:en_US-ryan-medium`, 2-cycle idle unload, `+2 MB`/utterance sabotage): post-warmup drift **+0 MB** (`<= 25 MB`), idle unload reclaimed **855 MB / 93.6%** with cycle-2 delta **-16 MB** (`<= +20 MB`), `+2 MB`/utterance leak sabotage caught (`+85 MB`, exit 1).
  - Catalogs (4/4), parity `--negative-control` spikes (5/5), packaging & budgets (`pack-tar.sh`, `check-budgets.sh`: archive **64M**, `espeak/` **14M**, `polyg2p/` **2.9M** `GLIBC_2.33`, `vst-ctl` **9 ms**, `vst-speechd` **7 ms`), `budget-sabotage.sh` (**7/7 caught**), `check-speechd-payload.sh`, and bare `podman` `ubuntu:22.04` (`--cpus 2`) `smoke-test.sh` all PASS.
  - Isolated ABBA zero-regression vs authentic shipped `v0.3.2` AppImage: cold idle RSS **68.92 MB** vs 66.84 MB (**+2.08 MB**, `<= +3 MB`); warm Supertonic `M1` RTF paired delta **+1.32%** (`<= +2%`), warm Piper `en_US-ryan-medium` RTF paired delta **-1.72%** (`<= +2%`).

### Post-Stage 5 — Voice Startup Latency & Reliability Pass (`/boost`) — **DONE** (2026-12-26)
- **Empirical 65-row benchmark (`i7-12800H` 20T + `RTX A2000 8 GB` CUDA):** established `EngineExecutionPolicy` (`Supertonic`, `Kokoro FP32`, `Piper`, `BlueTTS` GPU-eligible with automatic CPU fallback via `EngineGpuFallbackSynthesizer`; `Kokoro INT8`, `Phonon INT8`, `Phonikud`, `RenikudPlus` CPU-only at `CpuBudget.RecommendedDefaultThreads` = 4 on 8+ cores).
- **Budgets & preload:** raised 64-bit `DefaultMaxResidentModelMb64` `1500 -> 2560 MB` (32-bit stays `750 MB`) and `OptCacheManager.DefaultMaxBytes` `512 -> 1536 MB`; enabled non-blocking background startup preload + 1-word GPU/prefix warmup (`--no-preload` opt-out) and `PortalCopyKey.TryWarmSavedSession()`.
- **Diagnostics & teardown hardening:** truthful active-engine provider/thread reporting across Linux `status`/`config`/`diagnostics` and Windows `InferenceReport` + `SupertonicAdapter` warm telemetry preservation; tracked/drained off-gate disposals and IPC handlers (`BackgroundWorkTracker`) + clean post-`Dispose()` `_exit()` on Linux GPU packs to eliminate `libhostpolicy` `SIGABRT`; suppressed false portable-home upgrade banner in `InstallFingerprint`; added `DbusReply` guard against `Tmds.DBus.Protocol 0.21.3` `NoReplyExpected` buffer-pool double-return corruption.

### Post-Stage 5 — Windows 10 VM Verification Sweep & BlueTTS Tail-Click Fix — **DONE** (2026-12-27)
- **Windows 10 VM sweep (`TinyiWind10`, 8 GB RAM, 4 vCPU, no physical GPU):** Executed Stages 0–7 of [docs/WINDOWS-VM-SWEEP-PLAN.md](WINDOWS-VM-SWEEP-PLAN.md). Verified 0w/0e Release build, `Core.Tests` 2,229/2,229, `Launcher.Tests` 77/77 (after fixing 2 incomplete Phonikud/espeak JSON fixtures), `x64`/`x86` `polyg2p.dll` (2.57 / 2.44 MiB) + portable ZIP (79.3 MB, 6/6 tree-check sabotages caught), pure Apache-2.0/MIT onboarding, all 5 engines (17 voices) across 4 registry hives with exact hex LCIDs, 64-bit harness `ALL TESTS PASSED`, 32-bit `Stress 13` (**207 MB** Phonon `< 350 MB`, **723 MB** 5-engine peak `< 900 MB`), DirectML CPU fallback caching, CLI/--diag privacy, live x64+x86 speech (19 clips), 32-bit word boundaries, standard-user check, and clean `--unregister`.
- **Sweep fixes landed in `Dev`:** PowerShell 5.1 fixes in `build/build-polyg2p.ps1`; `TelemetryWriter` orphan-temp sweep (`{pid}.json*.tmp` + `.{pid}.json.*.tmp`) & cold-process `Stress 6` probe; one-click post-runtime re-registration in `RepairPlanner.ExecuteAllAsync` (`StatusTab.cs`); `TuneTab` `&` escape & `DefaultCfgScale` (`4.0`) alignment; `ExportTab` `AutoSize` grid fix (unclips `DSP rate:`); `check-zip-tree.ps1` `data\` check & `--version` probe log cleanup.
- **BlueTTS V3 between-sentence click/scratch fix:** Reproduced Hananel's 237-char (`265`-token, `193`-frame) sentence click on local `bluetts:noa`/`adam`/`maya`/`yael` (13/20 runs at `cap=300`, 3/5 on slow `0.72x` 185-token chunks): BlueTTS V3 emits a 15–20 ms high-frequency scratch burst immediately before its exact-zero `SIL_PAD` tail whenever a single chunk exceeds ~220 tokens or ~170 latent frames (~12 s). Fixed across both Linux and Windows via `BlueTtsAssets.EffectiveMaxChunkTokens` (`SafeMaxChunkTokens = 200`, scaled down proportionally below `1.0x` speed) + `BlueTtsSynthesizer.JoinRenderedChunks` (trims redundant internal seam silence to 100 ms/side with 3 ms cosine taper). Post-fix verification: **0/20** clicks across all 4 voices × 5 seeds, **0/5** at `0.72x`, **0** clicks in full `SentenceChunker + EdgeSilence + ChunkPostProcessor` pipeline.
- **Post-fix Windows VM re-verification & Linux AppImage refresh (2026-12-27):** Rebuilt & verified fresh Windows ZIP (**79.3 MB**, SHA-256 `f24630e5f6c5b61f2f1c746526f1b533b822883a3083c398d61c471dbff52bb4`, **0** `data/` entries, stray `data\` sabotage caught), `Launcher.Tests` **79/79**, 64-bit `--stress` **13/13 ALL PASSED** (incl. cold-child `Stress 6`), 32-bit `win-x86` `--stress` **13/13 ALL PASSED** (`Stress 13` 5-engine peak **511 MB** `< 900 MB`, Phonon **223 MB**), Windows BlueTTS long-sentence click check **0/5**, live SAPI idle-unload soak **537.6 MB -> 152.6 MB** (**385 MB** reclaimed automatically), and visual verification across all 6 Control Panel tabs (**Tune**, **Export**, **Pronunciations**, **Benchmark**, **Monitor**, **About**; fixed `UseMnemonic = false` on `AboutTab`). Also rebuilt & updated local Linux AppImage (`VibeSuperTonic-0.4.0-x86_64.AppImage`, 59 MB, verified 0 clicks on live CUDA BlueTTS render). Only physical-GPU Windows DirectML remains hardware-gated (VM has no GPU).
- **BlueTTS V3 residual-click & pause-colon follow-up fix (2026-12-27):** Addressed two user-reported live artifacts without touching `BlueTtsIpaText` parity: (1) lowered `BlueTtsAssets.SafeMaxChunkTokens` `200 -> 160` (catching 160–199 token sentences), added `BlueTtsSynthesizer.DeclickSilPadTail` (derivative + high-ZCR detector suppressing residual 10–40 ms `SIL_PAD`-wall bursts with 0/66 false positives on harsh EN/HE consonant endings + 5 ms/3 ms boundary cosine tapers), and added a 3 ms cosine taper on trimmed `ChunkPostProcessor` edges so DC-wander trims never step-click into inter-chunk silence; (2) added `BlueTtsSynthesizer.NormalizePauseColonsForInference` (maps ASCII `:` -> `,` right before `EncodeTagged` while strictly preserving IPA length mark `ː` `U+02D0` and spoken clock times/ratios) to prevent BlueTTS V3 from stalling on rare colons and dropping short words right after `:` (e.g. `"My recommendation: yes, always..."` dropped `"yes"` on ~17% of seeds -> 0/12 post-fix, verified ears-on). Verified on Linux (**3,083/3,083**, `bluetts-parity --negative-control` PASS, local CUDA AppImage refreshed & verified ears-on) and Windows VM (`Core.Tests` **2,231/2,231**, `Launcher.Tests` **79/79**, fresh ZIP **79.3 MB** SHA-256 `972901adc0b09290a86bd2e9154af9fcd93eeb053d4ab4faf5fb14ea03c66471`, live SAPI BlueTTS verified ears-on).

---

## 5. Hard Zero-Regression Budgets, Stress Suite & Code Audit Gates

### Numeric Performance & Size Gates (Checked After Every Stage)
| Metric | Hard Ceiling | How Checked |
| --- | --- | --- |
| Supertonic 3 & Piper RTF / TTFB | `<= +2%` vs v0.3.2 baseline | `BenchmarkStore` before/after comparison on identical hardware |
| `vst-ctl --version` & `vst-speechd --version` | `<= fork/exec floor + 35 ms` | `build/check-budgets.sh` (NativeAOT closure kept clean) |
| Cold daemon startup & idle RSS | Bind `< 100 ms`; idle RSS `<= +3 MB` | `DaemonStartupTests` + startup probe (zero eager model load) |
| Linux tarball & `polyg2p` payload | Tarball `< 75 MiB`; `polyg2p <= 4 MiB` | `build/check-budgets.sh` + `budget-sabotage.sh` |
| Multi-engine churn & idle-unload RSS | `<= 25 MB` post-warmup drift; idle unload returns within `<= +20 MB` of cold | Extended `spike/daemon-stress/rss-budget.py` (with 2 MB/utterance leak sabotage) |
| Windows `win-x86` working set | `< 350 MB` startup (Phonon/Kokoro); `< 900 MB` across 3-engine swap | Windows 10 VM `TestHarness --stress` (32-bit host) |

### Mandatory Stress & Sabotage Tests (Stage 5 Gate + Per-Stage Subsets)
1. **Mixed-Engine Multi-Run Torture:** Single utterance alternating `Kokoro 24 kHz + Phonikud-Piper 22.05 kHz + Phonon 24 kHz streaming + Supertonic 44.1 kHz + BlueTTS HE/EN` -> zero crashes, zero chipmunk rate mismatch, monotonic boundaries.
2. **Kokoro Coordinate-Drift Proof:** `TrimLeadingSilence + PitchSemitones(+3) + StretchFactor(1.4) + Resample(24k->44.1k)` -> `WordBoundary.Frame` matches transformed `WordTiming` within <= 1 ms.
3. **Phonon Streaming Abort / Pause / Rate-Change Storm:** 100x mid-KV-step cancels (`< 100 ms` unwind, zero ORT crash, zero `OrtValue` leak) + mid-block Pause/Rate/Next-Sentence via IPC & MPRIS2 (resumes at active word, click-free seam continuity check).
4. **Hebrew Calibration, RTL & Code-Switching Suite:** Phonikud `PiperCalibrator` + UI Sample/Test; Hebrew niqqud/geresh/gershayim (`שָׁלוֹם צה״ל ג׳אז`) highlighting & RTL arrowing; BlueTTS inline HE/EN offset accuracy.
5. **Idle-Unload vs SpeechD & Uninstall Race Fuzz:** Concurrent `RenderAsync` (SpeechD + Export) + `Speak` + `voice remove` + accelerated idle unload -> zero mid-render disposal, SpeechD 10-min suppression verified, zero resurrected directories.
6. **Hostile Input, `.optcache/` & External `.onnx_data` Sabotage:** Empty/emoji/100 KB/surrogates/RTL bidi/corrupt `.optcache/`/truncated `.part`/`../` path traversal.
7. **Packaging, ABI & Offline Flathub Verification:** `pack-tar.sh`, `pack-appimage.sh`, `smoke-test.sh` (`ubuntu:22.04`, `--cpus 2`), `check-speechd-payload.sh`, `objdump -T libpolyg2p.so` (`GLIBC <= 2.34`), offline `flatpak-builder`, Snap lint, Windows `check-zip-tree.ps1` PE arch verification, and `--negative-control` on all 4 parity spikes.

### Static Code Audit & Clean-Tree Gate (Every Stage)
- Grep audit for stale 2-engine assumptions (`== "piper"`, `!= VoiceEngine.Supertonic`, hardcoded `44100`, `models/onnx`, `SupertonicVoiceId`, `KnownSupertonicStyles`).
- Native resource audit: every `InferenceSession`, `OrtValue`, `RunOptions`, and `polyg2p` handle guarded by `OrtDrainGate` / `SafeHandle`; lock ordering `_emitGate -> _gate` preserved; zero blocking calls in `SpeechSession.Emitted` subscribers.
- Security & privacy audit: SHA-256 verified before atomic move; `StorePath.Under` on every disk path; zero spoken text (English or Hebrew) leaked into logs or redacted `--diag` ZIPs.
- Clean-tree & orphan audit: delete `.work/<stage>/` scratch folders when each stage ends, verify clean `git status`, run `python3 ~/Dropbox/#Cluade_skill/tools/build_hygiene.py prune <workspace>`, and commit via Shabbat-safe `sc`.

---

## 6. Execution Playbook: Fresh Chats, Subagents & `/swarm`

| Stage | Recommended Mode | File Ownership & Parallelism Rules |
| --- | --- | --- |
| **Stage 0A** *(Core contracts, DSP, Hebrew/RTL, `Onnx.Shared`)* | **1 fresh chat** (sequential; optional read-only research subagent) | Owns `Core/*` and `Onnx.Shared/OrtSessionFactory.cs` + `OrtDrainGate.cs`. Do **not** parallelize — defines every shared interface. |
| **Stage 0B** *(Daemon `EngineRegistry`, Streaming `SpeechSession`, UI, SpeechD)* | **1 fresh chat** (sequential) | Owns `Daemon/*`, `SpeechD/*`, `Ui/*`. Must hit green tests + zero-regression Supertonic/Piper benchmark before Stage 1. |
| **Stage 1** *(Phonikud + Piper-VITS Hebrew)* | **1 fresh chat** (fast 1-sitting win) | Owns `Onnx.Shared/Piper/PhonikudPhonemizer.cs`, `PiperVoiceConfig.cs`, `PiperRate.cs`, `piper-voices.json`, `check-piper-catalog.py`, `spike/phonikud-parity/`. Proves Stage 0 end-to-end on real Hebrew (MIT Phonikud diacritizer + CC BY-NC 4.0 `shaul` voice)! |
| **Stages 2 & 3** *(Kokoro 82M + Phonon 31M)* | **Parallel `/swarm`** (2 isolated `workspace:"share"` workers + 1 verifier) **OR** 2 fresh chats | **95% disjoint files:** Worker 1 owns `Onnx.Shared/Kokoro/*`, `Core/Models/Kokoro*`, `Daemon/Kokoro*`, `spike/kokoro-parity/`; Worker 2 owns `Onnx.Shared/Phonon/*`, `Core/Models/Phonon*`, `Daemon/Phonon*`, `spike/phonon-parity/`. Coordinator merges thin 5-line registration hooks and runs **serialized** `dotnet test VibeSuperTonic.linux.slnx -m:1` (never parallel MSBuild in one tree!). |
| **Stage 4** *(BlueTTS V3 + `polyg2p` + `RenikudPlus`)* | **1 fresh chat** (optionally 1 `workspace:"share"` subagent for Rust `build/polyg2p-ffi/` while main agent builds C# `RenikudPlus` + `BlueTtsSynthesizer`) | Disjoint directories (`build/polyg2p-ffi/` + Flathub/Snap vs `Onnx.Shared/BlueTts/*` + `Core/Text/HebrewTextNormalizer.cs` + `spike/bluetts-parity/`). |
| **Stage 5** *(Windows SAPI 5, Stress Suite & Final Code Audit)* | **1 fresh chat** + 1 independent read-only audit subagent (or `/boost`) | Owns `Engine/*`, `Launcher/*`, `build/pack-zip.ps1`, `build/check-zip-tree.ps1`, `MultiEngineStressTests.cs`, and Windows 10 VM verification pass. |

### Per-Stage Exit Checklist (Before Opening the Next Chat)
1. `dotnet build VibeSuperTonic.linux.slnx -c Release --no-incremental` -> 0 warnings, 0 errors; `dotnet test VibeSuperTonic.linux.slnx -m:1` -> 100% green.
2. Zero-regression benchmark & budget checks pass (`check-budgets.sh`, Supertonic 3 & Piper RTF/TTFB within +2%, cold daemon RSS within +3 MB).
3. Every new check/test observed failing once before passing (sabotage proof).
4. Delete all `.work/<stage>/` temp downloads/scripts, confirm zero untracked orphan files in `git status`, run `build_hygiene.py prune`, update stage status in `docs/MULTI-ENGINE-PLAN.md`, and commit via `sc`.
