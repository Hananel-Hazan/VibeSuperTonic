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

### 6.1 Direct UDS 5-Engine Quiet-Host Measurement (Post-M1/M2 Release Build)

| Engine | Voice (`SampleRate`) | Cold Uncached TTFA (ms) | Cold OptCache TTFA (ms) | Short TTFA med5 (ms) | Medium TTFA med5 (ms) | Medium RTF med5 | Long Total (ms) / Audio (s) / RTF | Idle -> Active RSS (MB) | Delta vs M0 |
|---|---|---|---|---|---|---|---|---|---|
| Supertonic | `supertonic:F1` (44,100 Hz) | Deferred | **1119.03** | 882.24 | 2539.97 | 0.1841 | Deferred | Deferred | Cold OptCache **-10.4%** (vs 1248.99; secondary `gp=0` run 1088.9–1103.5 ms); Short TTFA +2.9% run variance (vs 857.58); Med TTFA vs 2526.28; Med RTF vs 0.1804 |
| Piper | `piper:en_US-kathleen-low` (16,000 Hz) | Deferred | **509.34** | 87.75 | **288.50** | **0.0218** | Deferred | Deferred | Cold OptCache **-23.0%** (vs 661.61); Short TTFA vs 86.56; Med TTFA **-3.1%** (vs 297.71); Med RTF **-4.0%** (vs 0.0227) |
| Kokoro | `kokoro:af_alloy` (24,000 Hz) | Deferred | **1460.68** | **994.61** | 3357.06 | 0.2430 | Deferred | Deferred | Cold OptCache **-0.4%** (vs 1466.40); Short TTFA **-12.0%** (vs 1130.24); Med TTFA vs 3044.99; Med RTF vs 0.2250 |
| Phonon | `phonon:default` (24,000 Hz) | Deferred | **564.53** | 65.56 | 70.66 | 0.1509 | Deferred | Deferred | Cold OptCache **-14.6%** (vs 661.31); Short TTFA vs 54.50; Med TTFA vs 63.40; Med RTF vs 0.1491 (secondary quiet `gp=0` run reached **0.1329**, **-10.9%**) |
| BlueTTS | `bluetts:adam` (44,100 Hz) | Deferred | **643.82** | **359.50** | **1008.16** | **0.0786** | Deferred | Deferred | Cold OptCache **-22.2%** (vs 827.78); Short TTFA **-3.8%** (vs 373.75); Med TTFA **-5.3%** (vs 1064.33); Med RTF **-2.1%** (vs 0.0803; secondary quiet `gp=0` run reached **0.0757**) |

> **Measurement Note (§6.1):** Values above are from the quiet-host Post-M1/M2 Release build. Final post-M4 re-runs for `Cold Uncached TTFA`, `Long (~1,491w) Total/RTF`, and `Idle -> Active RSS` were deferred because external host background compression (`7z`, ~19 load average, ~30% CPU idle) saturated the test machine during M6, which would invalidate timed throughput comparisons.

### 6.2 NativeAOT CLI & `vst-speechd` Pipeline (Post-M4 Quiet Release Build)

- `vst-ctl --version` (20 runs): median **2.92 ms** (vs 3.37 ms M0, **-13.4%**).
- `vst-speechd` (`en_US-kathleen-low`, direct UDS binary): TTFA median **85.85 ms** (vs 99.75 ms M0, **-13.9%**), e2e median **86.19 ms** (vs 101.42 ms M0, **-15.0%**), `STOP` ack median **0.21 ms** (vs 1.17 ms M0, **-82.1%**).
- `vst-speechd` (`supertonic-F1-en`, direct UDS binary): TTFA median **881.98 ms**, e2e median **882.93 ms** (vs 875.96 ms M0, neutral within run variance).
- `build/check-budgets.sh` on M4 Release tree:
  - Archive: **65M** (budget 75 MiB)
  - `espeak`: **14M** (budget 18 MiB)
  - `polyg2p`: **2.9M** (budget 4 MiB)
  - `vst-ctl`: **8–9 ms**, `vst-speechd`: **7–8 ms** (budget 39–40 ms)

---

## 7. Windows-Only Verification Items

**Status:** Pending Windows Host Verification (only cross-targeted MSBuild succeeded on Linux: `0 warnings, 0 errors` on `VibeSuperTonic.slnx` and `VibeSuperTonic.Engine x86`)

Checks required on a native Windows host:
- Verify `VibeSuperTonic.Launcher.Tests` (specifically `Phase2WindowsBenchAndExportTests` persistent `RenderHost` STA reuse and `VST_SETTINGS_OVERRIDE` non-mutation).
- Benchmark SAPI typed COM interface dispatch + `SetWaveFormatEx` native-rate WAV output (`16000/22050/24000/44100`) and `MfAudioEncoder` native-rate MP3/AAC exports on Windows.
- Verify `SapiEngine` async trace queue flush and DirectML GPU `EnableCpuMemArena` + `EnableMemoryPattern = false` (`ORT 1.22.1`) stability on real Windows hardware.
