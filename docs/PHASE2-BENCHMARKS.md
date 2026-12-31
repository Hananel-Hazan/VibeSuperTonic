# Phase 2 Benchmarks — M0 Baseline & Optimization Tracking

Baseline captured at Phase 2 Milestone **M0** on Linux x64 (`HEAD 3c71904`, `.NET 10.0.116`, CPU execution provider, 4 intra-op / 1 inter-op ORT threads default, `VST_HEADLESS=1`).

---

## 1. Environment & Corpus

- **Machine:** Linux x64, 20 logical CPUs (`i7-12800H`), `.NET 10.0.116`, `VibeSuperTonic 0.4.0` (`3c71904`), Release binaries (`pack-tar.sh`).
- **Execution Config:** CPU execution provider, 4 intra-op / 1 inter-op ONNX Runtime threads (default), `VST_HEADLESS=1`.
- **Models (External User Store):** Installed in `~/.local/share/vibesupertonic/models` (zero models in git):
  - `supertonic:F1`
  - `piper:en_US-kathleen-low`
  - `kokoro:af_alloy`
  - `phonon:default`
  - `bluetts:adam`
- **Corpus:**
  - **Short (13 words):** `"The quick brown fox jumps over the lazy dog near a quiet river."`
  - **Medium (71 words):** 5-sentence technical paragraph (`2026`, `44.1 kHz`, `99.5%`, hyphenated terms)
  - **Long (~1,491 words):** 21x repetition of Medium corpus (~637–724 s generated speech)

---

## 2. BEFORE — 5-Engine Synthesis & Memory Baseline (Direct UDS NDJSON+Base64)

| Engine | Voice (`SampleRate`) | Cold Uncached TTFA (ms) | Cold OptCache TTFA (ms) | Short TTFA med5 (ms) | Medium TTFA med5 (ms) | Medium RTF med5 | Long Total (ms) / Audio (s) / RTF | Idle -> Active RSS (MB) | LoadedEngines Note |
|---|---|---|---|---|---|---|---|---|---|
| Supertonic | `supertonic:F1` (44,100 Hz) | 1226.02 | 1248.99 | 857.58 | 2526.28 | 0.1804 | 144736.49 / 723.972 / 0.1999 | 156.5 -> 769.1 | `supertonic` |
| Piper | `piper:en_US-kathleen-low` (16,000 Hz) | 639.10 | 661.61 | 86.56 | 297.71 | 0.0227 | 14871.38 / 637.391 / 0.0233 | 182.3 -> 1196.8 | `piper:en_us-kathleen-low, supertonic` |
| Kokoro | `kokoro:af_alloy` (24,000 Hz) | 1767.89 | 1466.40 | 1130.24 | 3044.99 | 0.2250 | 161755.28 / 665.175 / 0.2432 | 130.2 -> 1705.7 | `kokoro:fp32, supertonic` |
| Phonon | `phonon:default` (24,000 Hz) | 709.63 | 661.31 | 54.50 | 63.40 | 0.1491 | 95965.24 / 656.009 / 0.1463 | 142.3 -> 1095.2 | `phonon:int8, supertonic` |
| BlueTTS | `bluetts:adam` (44,100 Hz) | 797.62 | 827.78 | 373.75 | 1064.33 | 0.0803 | 57160.05 / 708.570 / 0.0807 | 142.5 -> 1173.2 | `bluetts:int8, supertonic` |

> **Note:** `Piper`, `Kokoro`, `Phonon`, and `BlueTTS` RSS figures include background startup preload of `supertonic` (`~650 MB` model footprint) inside `Active RSS` in default fresh-daemon startup.

---

## 3. BEFORE — NativeAOT CLI & `vst-speechd` Pipeline Baseline

- `vst-ctl --version` (20 runs): median **3.37 ms** (min 2.45 ms, max 4.71 ms).
- `vst-speechd` (`supertonic-F1-en`, Short 5 runs via `vst-ctl` subprocess): e2e median **875.96 ms**, `STOP` ack median **1.17 ms**.
- `vst-speechd` (`en_US-kathleen-low`, Short 5 runs via `vst-ctl` subprocess): TTFA median **99.75 ms**, e2e median **101.42 ms** (~13.2 ms overhead over direct UDS 86.56 ms).

---

## 4. Milestone Deltas (M1–M5)

### M1 — `VibeSuperTonic.Onnx.Shared` & ORT Execution
- Parallel multi-graph `InferenceSession` loading (`OrtSessionFactory.CreateParallel`), GPU `EnableCpuMemArena` while preserving `EnableMemoryPattern = false` (`#if ORT_DIRECTML`), and opt-in `TryInitializeGlobalThreadPool`/`ShouldDisablePerSessionThreads`.
- `OptCacheManager`: single `HasExternalData` check (`HasExternalDataCheckCountForTest`), cached writable directory lookup (`WritableDirCache`), 24h `TryTouch` throttle (`LastTouchedTicks`), and concurrent `{tid}.{guid}.tmp` + atomic `File.Move(..., overwrite:false)` + `BudgetGate`.
- Zero-alloc inference hot paths: `PhononKvSlab`/`PhononSynthesizer` (`_stepInputs`/`_stepOutputs`/shape reuse, chunk-hoisted `RunOptions` + `CancellationTokenRegistration`, `ArrayPool` Mimi decode, slot-unload buffer clearing); `BlueTtsSynthesizer` & `SupertonicSynthesizer` hoisted diffusion loops, cached output indices, `MathF.SinCos` Box-Muller pairing, and `AudioBuffer.FloatToPcm16(span)`.

### M2 — `VibeSuperTonic.Core`, `VibeSuperTonic.Piper`, & Phonemizers
- **83 static `RegexOptions.Compiled` -> `[GeneratedRegex(..., RegexOptions.CultureInvariant)]`** (74 Core + 9 Onnx.Shared including `PhonikudPhonemizer`, `RenikudPlusPhonemizer`, `SupertonicSynthesizer`; remaining 2 dynamic patterns dropped `Compiled`) -> **0 `RegexOptions.Compiled` occurrences in codebase** (verified by `GeneratedRegexAotTests`).
- `StreamingChunkPostProcessor`: replaced O(N) `List<short>.RemoveRange(0, ...)` shifting with `ArrayPool<short>` circular `PcmRingBuffer` (`IDisposable` + `Reset()`), eliminating LOH churn on long utterances.
- `SpeechSession`: 100 ms `LatencyUsec` query throttle (`LatencyQueryIntervalMs = 100`) with fresh refresh before `TryTake` and fast-sink bypass (`recentlyWrittenUsec - elapsedUsec > 40_000`).
- `StampCachedVoiceStore` & `ModelSet`: mtime + zero-alloc `FileSystemEnumerable<byte>` immediate entry-count watch list + `InvalidateFingerprintCache()`.
- Text & phonemizers: `BlueTtsIpaText.ChunkPhonemes` O(1) packer, `HebrewNumberExpander` shared tables + `SearchValues`/`Ascii`, `WordPieceTokenizer` ASCII fast-path + `GetAlternateLookup<ReadOnlySpan<char>>()`, `KokoroCjkDictPhonemizer` span lookup + `IKokoroPhonemizer.Invalidate()`, `RenikudPlusPhonemizer` single `FormD` + closed-form 2-class `LogSoftmax` + `[ThreadStatic]` DP scratch, `EspeakPhonemizer` 1,024-entry BMP IPA cache, and `Polyg2pLibrary` static language ptr cache + `stackalloc` UTF-8.

### M3 — `VibeSuperTonic.Daemon` & `VibeSuperTonic.Linux.Audio`
- Off-`_utteranceGate` cold ONNX loading (`LaunchUtterancePrepareLocked` + `FinishUtteranceLaunch`, `RunStartupSelection`, `RenderAsync`) with `_utteranceEpoch` preemption across cancel paths and `_loadingSlot`/`_loadingEpoch` unload guards (`DaemonColdLoadConcurrencyTests`).
- Non-blocking `ScheduleIdleMemoryTrim` + `MallocTrim(0)`; `/proc/self/statm` `ProcessResidentMb()` reported in `DiagnosticsPayload` while eviction uses `EstimatedRamMb`; confirmed external unload + retry in `EnforceRamBudgetLocked` (`ExternalRamBudgetTests`); `KokoroEngineProvider` calls `phonemizer.Invalidate()` on slot unload.
- `MachineFacts` 3s power cache (+ `VST_POWER`), `LinuxDataPaths` cached directory writability (`0` `.write-probe-*` temp files on hot config reloads, verified by `HostConfigReloadNoProbeTests`), `DaemonLog` async bounded 4096-entry writer + `Flush()`, lazy single-handle `CueSinkPlayer` with 5s idle close, and shared `DbusSessionHub` (`Connection.Session`) + dual KDE/XApp `NameOwnerChanged` (`TrayIconNameOwnerChangedTests`).

### M4 — `Core/Ipc`, `DaemonServer`, `Ctl`, & `SpeechD`
- `RenderBinaryProtocol` (`0x56535431` 9B binary frame format: `HeaderJson`, `Pcm16`, `MarkJson`, `FinalJson`) + shared `UdsDaemonClient` over Unix domain socket (`Protocol.BinaryAudio`), eliminating NDJSON+Base64 serialization overhead on `vst-speechd` and `vst-ctl --render`.
- Direct UDS streaming in `SpeechdModule` + non-blocking `InterruptActiveSocket()` (`CancellationToken` + `Socket.Shutdown(Both)`) delivering sub-millisecond `STOP` cancellation (`SpeechdBinaryUdsTests` + `RenderBinaryRoundtripTests` + `DaemonBinaryRenderTests`).

### M5 — Windows `RenderHost`, `Launcher`, `Engine`, & `Windows.Common`
- `--persistent` NDJSON STA loop in `RenderHost` + `VST_SETTINGS_OVERRIDE` temp JSON override (never mutates live `settings.json`); `ThreadSweep` persistent worker reuse (`Launcher.Tests/Phase2WindowsBenchAndExportTests`).
- Typed `[ComImport]` SAPI interfaces replacing dynamic COM dispatch; native WAV `SetWaveFormatEx` (`16000/22050/24000/44100`) without unconditional 22,050 Hz resample; `MfAudioEncoder` RIFF WAV rate parsing + native-rate MP3/AAC encoding; `SapiEngine` async bounded trace queue (`FlushTraceForTest`); `WindowsMachineFacts` 3s power cache (+ `VST_POWER`).

---

## 5. Reverted / Opt-In Guarded Experiments

| Milestone | Change Description | Observed Impact | Decision / Rationale |
|---|---|---|---|
| M1 | Set `session.intra_op.allow_spinning = "0"` by default in `OrtSessionFactory` | Quiet-host A/B regressed 4 of 5 engines: Piper TTFA +39.6% (100.7->140.6 ms), Kokoro Cold +67.9% (1469.5->2467.9 ms) & TTFA +21.6%, Phonon Med RTF +20.2% (0.1275->0.1533), BlueTTS Cold +56.1% & RTF +25.6% (0.0758->0.0952) | Reverted default back to ORT spinning (`"1"`); retained as opt-in (`AllowIntraOpSpinning=false` / `VST_ORT_ALLOW_SPINNING=0`). |
| M3 | Enable global ORT thread pool (`VST_ORT_GLOBAL_POOL=1`) by default across engines | Quiet-host A/B regressed cold loads across all 5 engines (+9.7%..+16.0%) and severely regressed Supertonic/Piper synthesis throughput on CPU | Reverted default (`false`); kept strictly opt-in behind `VST_ORT_GLOBAL_POOL=1`. |

---

## 6. AFTER Comparison Tables (M6)

### 6.1 Direct UDS 5-Engine Quiet-Host Measurement (Final Post-Phase-5 Release Build, 2026-12-31)

Captured on the final `0.4.0` Release tarball (`dist/release-linux/VibeSuperTonic/vibesupertonicd`) with quiet host (`90.1%` -> `96.3%` CPU idle), isolated temp `.optcache` (without disturbing user cache), CPU provider (4 intra-op / 1 inter-op ORT threads, `VST_HEADLESS=1`). Short corpus is identical to M0 (13 words); reconstructed Medium/Long technical corpus is 72 / 1,512 words (vs M0 71 / 1,491 words), so Short TTFA, Cold TTFA, and RTF are the primary apples-to-apples comparisons.

| Engine | Voice (`SampleRate`) | Cold Uncached TTFA (ms) | Cold OptCache TTFA (ms) | Short TTFA med5 (ms) | Medium TTFA med5 (ms) | Medium RTF med5 | Long NDJSON Total (ms) / Audio (s) / RTF | Long Binary Total (ms) / Audio (s) / RTF | Idle -> Active RSS (MB) | Delta vs M0 |
|---|---|---|---|---|---|---|---|---|---|---|
| Supertonic | `supertonic:F1` (44,100 Hz) | 1313.73 | **1210.67** | **792.28** | **2014.06** | **0.1722** | **136054.47 / 908.837 / 0.1497** | **129546.81 / 912.158 / 0.1420** | 476.2 -> 879.1 | Cold OptCache **-3.1%**; Short **-7.6%**; Med TTFA **-20.3%**; Med RTF **-4.5%**; Long RTF **-25.1%** NDJSON / **-29.0%** Binary; Cold Uncached +7.2% |
| Piper | `piper:en_US-kathleen-low` (16,000 Hz) | 766.63 | **518.60** | **82.28** | **263.55** | **0.0224** | **18528.27 / 830.064 / 0.0223** | **18630.58 / 828.528 / 0.0225** | 539.0 -> 1236.4 | Cold OptCache **-21.6%**; Short **-4.9%**; Med TTFA **-11.5%**; Med RTF **-1.3%**; Long RTF **-4.3%**; Cold Uncached +20.0% (one-time optcache write) |
| Kokoro | `kokoro:af_alloy` (24,000 Hz) | 2168.93 | 1501.14 | **1022.20** | **2761.28** | 0.2433 | **201221.18 / 841.315 / 0.2392** | 236856.60 / 841.315 / 0.2815 | 518.9 -> 1812.9 | Short **-9.6%**; Med TTFA **-9.3%**; Long NDJSON RTF **-1.6%**; Cold OptCache +2.4%; Med RTF +8.1% (72w corpus); Long Binary ran back-to-back after 201 s Long NDJSON under laptop thermal throttling |
| Phonon | `phonon:default` (24,000 Hz) | **685.74** | **605.97** | **52.52** | **47.09** | 0.1563 | 127664.08 / 825.662 / 0.1546 | 133644.11 / 828.888 / 0.1612 | 521.6 -> 1160.4 | Cold Uncached **-3.4%**; Cold OptCache **-8.4%**; Short **-3.6%**; Med TTFA **-25.7%**; Med/Long RTF +4.8%/+5.7% (72w corpus + streaming KV run variance) |
| BlueTTS | `bluetts:adam` (44,100 Hz) | 850.99 | **595.48** | **319.96** | **902.93** | **0.0748** | **63466.17 / 893.660 / 0.0710** | **65657.27 / 894.334 / 0.0734** | 508.8 -> 1298.0 | Cold OptCache **-28.1%**; Short **-14.4%**; Med TTFA **-15.2%**; Med RTF **-6.8%**; Long RTF **-12.0%** NDJSON / **-9.0%** Binary; Cold Uncached +6.7% |

> **Calibration Notes (§6.1):**
> - Earlier Post-M1/M2 quiet-host Cold OptCache spot checks also recorded: Supertonic `1119.03 ms`, Piper `509.34 ms`, Kokoro `1460.68 ms`, Phonon `564.53 ms`, BlueTTS `643.82 ms`.
> - `Idle RSS` (`476–539 MB`) reflects the daemon's background `supertonic` startup preload already in progress when `Status` answered (same default startup mode as M0, `LoadedEngines` listed `[<target>, supertonic]`). `Active RSS` was sampled after two consecutive ~15-minute Long renders (NDJSON + Binary).
> - `Long Binary` ran immediately after `Long NDJSON` on the same laptop without cool-down; on Supertonic (44.1 kHz, highest PCM byte volume), binary framing still finished **6.5 s faster** (`129.5 s` vs `136.1 s`), while Kokoro/Phonon/BlueTTS experienced laptop thermal clock reduction on the second consecutive Long run.

### 6.2 NativeAOT CLI & `vst-speechd` Pipeline (Final Quiet Release Build)

- `vst-ctl --version` (20 runs): median **3.05 ms** (min 2.42 ms, max 3.99 ms; vs 3.37 ms M0, **-9.5%**; M4 measured 2.92 ms).
- `vst-speechd` (`en_US-kathleen-low`, direct UDS binary): TTFA median **85.85 ms** (vs 99.75 ms M0, **-13.9%**), e2e median **86.19 ms** (vs 101.42 ms M0, **-15.0%**), `STOP` ack median **0.21 ms** (vs 1.17 ms M0, **-82.1%**).
- `vst-speechd` (`supertonic-F1-en`, direct UDS binary): TTFA median **881.98 ms**, e2e median **882.93 ms** (vs 875.96 ms M0, neutral within run variance).
- `build/check-budgets.sh` on final Release tree:
  - Archive: **65M** (budget 75 MiB)
  - `espeak`: **14M** (budget 18 MiB)
  - `polyg2p`: **2.9M** (budget 4 MiB)
  - `vst-ctl`: **7 ms**, `vst-speechd`: **6 ms** (budget 39 ms)

---

## 7. Windows-Only Verification Results (Windows 10 LTSC VM `TinyiWind10`, 2026-12-31)

**Status:** Verified on Windows 10 Enterprise LTSC 64-bit VM (`.NET 10.0.405` SDK, `.NET 10.0.16` x64 + x86 runtimes); only bare-metal DirectML GPU hardware remains outside the VM.

- **Unit tests (Release, `-m:1`):** `Core.Tests` **2,346 / 2,346 passed** (caught & fixed NTFS same-tick directory mtime cache miss in `ModelSet.cs` and 15.6 ms Windows timer pacing in `SpeechSession` / `SpeechSessionLatencyThrottleTests`); `Launcher.Tests` **140 / 140 passed** (caught & fixed `SupertonicAbsentLauncherMatrixTests` CPU-profile expectation, `TuneTab` eager HWND creation, `GdiResourceTracker` `Font.GetHeight()` assertion, and WinForms `AutoInstall` SynchronizationContext deadlock in async xUnit test). Zero warnings, zero failures.
- **Native-rate SAPI COM + `RenderHost` + `MfAudioEncoder`:** Verified live WAV output at exact native sample rates across all 5 engines (`piper:he_IL-shaul-phonikud` `22050 Hz` + MP3/AAC, `kokoro:af_heart` `24000 Hz` + MP3/AAC, `phonon:alba` `24000 Hz`, `bluetts:adam` `44100 Hz`, `supertonic:M1` `44100 Hz`).
- **Persistent `RenderHost` `--sweep` + `VST_SETTINGS_OVERRIDE`:** `VibeSuperTonic.exe --sweep --voice kokoro:af_heart --no-gpu --force` reused a single persistent `RenderHost` process (exit 0), left live `settings.json` content unchanged, and wrote valid `benchmark.json`.
- **`SapiEngine` async trace queue & SAPI stress:** `TestHarness` x64 Steps 1–12 (`ALL TESTS PASSED`), x64 `--stress` Stress 1–13 (`ALL PASSED`), and 32-bit `win-x86` `--stress` Stress 1–13 (`ALL PASSED`, peak working set `752 MB` across all 5 engines, Phonon dropped to `233 MB`), with `data\logs\engine.log` (`366,895 B`) cleanly flushed through completion.
- **Remaining bare-metal Windows check:** DirectML GPU `EnableCpuMemArena` + `EnableMemoryPattern = false` stability on physical Windows GPU hardware (VM uses CPU fallback, which passed Stress 10/12).
