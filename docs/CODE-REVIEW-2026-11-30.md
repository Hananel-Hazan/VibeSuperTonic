# Code review, 2026-11-30: re-audit after v0.3.0 and new findings

Tree reviewed: branch `Dev` at `5ffb10e` (v0.3.0 shipped), clean.
Linux clean build (`VibeSuperTonic.linux.slnx`): **0 errors, 24 warnings** (down from ~1,400 on 2026-11-09; only 2 in product code).
Windows C# compilation (`EnableWindowsTargeting=true`, Engine with `EnableComHosting=false`): **0 errors**, Engine 0 warnings, Launcher 0 warnings, TestHarness 1 warning (`Program.cs:1493` unused `sentenceEvents`).
Linux tests (run serially): Core **1,826**, Daemon **273**, SpeechD **138** — **2,237 passing** (up from 2,027; +210 tests).

How it was done: five parallel read-only audits against the current code (Core & Onnx.Ort; Daemon & vst-ctl; SpeechD, RenderHost & UI; Windows Engine, Launcher & TestHarness; Build scripts, CI & Docs), followed by direct source re-checks and measurements against the built artifacts and git tags. Every item from [CODE-REVIEW-2026-11-09.md](CODE-REVIEW-2026-11-09.md) (items 1–111) was verified against the live code rather than trusted from [FIX-PLAN-2026-11-09.md](FIX-PLAN-2026-11-09.md).

Labels: **Measured** = verified directly against a built artifact, git tag, or compiler output here. **Re-checked** = code quoted and re-read directly by the merging pass. **CONFIRMED** = traced end to end in source. **PLAUSIBLE** = code confirmed, user-visible trigger plausible.

New items continue numbering at **112** so references to items 1–111 never collide. Items already tracked in [docs/WINDOWS-PLAN.md#open-batch5](WINDOWS-PLAN.md#open-batch5) or [README.md](../README.md)'s open list are not repeated unless new evidence changed their scope.

---

## Summary of the 2026-11-09 list (111 items)

| Status | Count | Item numbers |
| --- | ---: | --- |
| **Fixed** | 76 | 1–8, 10–14, 16–23, 25–27, 30–38, 40–41, 43, 48–51, 53–54, 56–58, 60–62, 64, 67, 70–72, 75–78, 80–84, 86–88, 92–93, 95–96, 98, 102–107 |
| **Partially fixed** | 20 | 15, 24, 39, 42, 45–47, 66, 68–69, 73–74, 79, 89–91, 94, 99–101 |
| **Still open** | 10 | 28–29, 44, 55, 59, 65, 97, 109–111 |
| **Closed / decision** | 5 | 9 (measured not a bug), 52 (documented `start /wait`), 63 (verified non-blocking), 85 (measured 3.9/4.6 ms), 108 (accepted trade-off) |

---

## 1. Fix first (new and upgraded high-impact issues)

These can crash the daemon or Windows host, break a shipped 0.3.0 feature, leave silent errors, or ship junk in releases.

112. **Concurrent `pa_simple` calls and native use-after-free risk on interrupting hotkeys.** Re-checked. `Core/Audio/LazyAudioSink.cs:173-183, 272-284, 293-312` holds `_gate` only while reading `_inner`, then calls `sink.Write`/`sink.Drain` unlocked (`PulseAudioSink` has no internal lock; its own doc at `Linux.Audio/PulseAudioSink.cs:15-22` states `pa_simple` is single-writer-only). When `ReadSelection`, `Seek`, `seek --sentence`, or `rate +1` arrives during playback, `DaemonServer.NotReadyToSpeak()` calls `_sink.TryOpen()` **before** `_session.Restart()` stops the worker. That runs `pa_simple_get_latency` concurrently with `pa_simple_write`/`pa_simple_drain` — and if `IsAlive` fails during an audio hiccup, `DropLocked()` calls `pa_simple_free(_handle)` while the worker is still inside native `libpulse-simple` code (native UAF / SIGSEGV). Fix: track in-flight `Write`/`Drain` in `LazyAudioSink` (like `OrtSynthesizer`'s `_inFlight` + `_drained`); skip `IsAlive`/`DropLocked` while active, and stop playback before probing/retuning on interrupting verbs.

113. **Windows: watchdog timeout disposes `RunOptions` and `InferenceSession`s while orphaned `callTask` is still running, and `SPVES_ABORT` cannot terminate `Run()`.** Re-checked. `Engine/Synth/SupertonicAdapter.cs:567-606, 627`: when inference exceeds `SynthCallWatchdogMs` (30 s), throwing exits `using var runOptions` immediately while `callTask` is still executing, and `catch (IsDeviceLoss)` schedules `Task.Run(() => dead.Dispose())` on all four `InferenceSession`s underneath the live call (unlike Linux `OrtSynthesizer.cs:256-258`, which defers dispose until drained). Also `cancellationToken` is never registered to set `runOptions.Terminate = true`, so SAPI `SPVES_ABORT` cannot cancel an in-flight native `Run()`. Fix: dispose `runOptions` and `dead` only in `callTask.ContinueWith(...)` after it unwinds (leaking if a driver wedges forever), and register `cancellationToken` to set `runOptions.Terminate = true`.

114. **The main hotkey (`vst-ctl read`) never re-evaluates CPU/GPU provider policy.** Re-checked. `Daemon/DaemonServer.cs:1812` calls `_switch?.ReevaluateWhenIdle()` only inside `StartSpeaking` (`Speak` and `Toggle`). `ReadSelection` (`:1376-1456`, bound to `Ctrl+\`` and `Ctrl+Alt+~`), `RestartAt` (`:1637-1660`), and `RenderAsync` (`DaemonServer.Render.cs:55-145`) never call it. Unplugging AC power (the battery rule), toggling `Provider` (`cpu`/`gpu`/`auto`), or changing `OnnxInterOpThreads` in the Tune tab never takes effect on the main hotkey until daemon restart. Fix: call `_switch?.ReevaluateWhenIdle()` inside `PlanUtterance` once idle (and at the top of `RenderAsync` when idle).

115. **Piper download resume (items 47 & 89) never works, and `ModelDownloader` moves unverified files into place before checking SHA-256.** Re-checked.
     - `Core/Models/PiperVoiceInstaller.cs:180-193, 290-293`: `PruneAsync` deletes the entire voice directory (`Directory.Delete(dir, recursive: true)`) on cancel or failure, wiping the `.part` file that `ModelDownloader` just preserved. Every cancelled/dropped Piper download restarts from byte 0.
     - `Core/Models/ModelDownloader.cs:183-186, 267`: `DownloadAsync` calls `File.Move(tmp, fullPath, overwrite: true)` **before** `VerifyAsync` runs, and never deletes `fullPath` on hash mismatch — leaving corrupt weights at `models/onnx/<file>.onnx` if all mirrors fail.
     - Fix: verify `tmp` *before* `File.Move(tmp, fullPath, overwrite: true)` (deleting `tmp` on mismatch); in `PruneAsync`, remove only unverified final manifest files, preserving `*.part` and deleting `dir` only when empty. Add a `PiperVoiceInstaller` cancel-then-resume test.

116. **Every shipped 0.3.0 Linux package leaks two `.wav` probe files at the root.** Measured directly in `dist/VibeSuperTonic-0.3.0-linux-x64.tar.gz` (`VibeSuperTonic/.espeak-bare.wav` and `VibeSuperTonic/.espeak-audio.wav`, 28,986 B each). `build/pack-tar.sh:574-582, 628-635` deletes `.err` files but never deletes the `.wav` files, so they ship in the tarball, AppImage, Snap, and Flatpak. Fix: write probe outputs to a `mktemp -d` outside `$staging` cleaned by `trap` (or `rm -f` both `.wav` files).

117. **Windows CLI parser matches value-flag arguments as commands (`--bench --text --unregister` uninstalls all voices), and `--set` lacks range checks.** Re-checked. `Launcher/Program.cs:106-154`: `TryFindUnknownArgument` skips the token after `--text`/`--voice`/`--words`/`--set`, but `HasFlag`/`Has` scans `args.Any(...)` blindly. `VibeSuperTonic.exe --bench --text --unregister` passes validation and runs `Registration.Unregister` at `:106`. Multiple `--set` pairs or combined commands silently drop extras. Furthermore, `TrySetSingle` (`Launcher/EngineSettings.cs:539-578`) performs no range checks and `SapiEngine.cs:859` passes `TotalStep` unclamped: `--set totalstep=0` skips the denoising loop (`SupertonicSdk.cs:443`) and sends Gaussian white noise to the vocoder; `preset=999` bypasses enum bounds. Fix: parse `args` once tracking consumed value indices; reject conflicting commands; validate `--set` via `KnobRanges` / `[2, 24]` / `Enum.IsDefined`, and clamp `TotalStep >= 1` defensively in `SapiEngine`.

118. **Windows `TelemetryWriter.Update`: thread-safety regression from item 68.** Re-checked. `Engine/Telemetry/TelemetryWriter.cs:44, 97-132, 172`: item 68 replaced per-tick `Process.GetCurrentProcess()` with shared static `_self`, but `lock (_gate)` is still acquired only at `:172` (around `WriteAtomic`). Under concurrent `Speak()` calls (e.g., `Stress1_ConcurrentSpeakers`), two threads concurrently call `_self.Refresh()` (which nulls internal process info) while reading `TotalProcessorTime`/`WorkingSet64` and mutating `_engineCpuStart*`/`_last*`. Fix: acquire `lock (_gate)` before `_self.Refresh()` (and in `BeginUtterance()`), and read `_processName` from `_self` instead of an undisposed `GetCurrentProcess()` at `:389`.

119. **Never-run 4C UI features ship with four confirmed breakage bugs.** Re-checked (FIX-PLAN noted 4C was never run).
     - `Ui/ReaderTab.cs:254, 420-425`: `OnFileDrop` sets `_notice.Text` on oversized/unreadable/refused files without setting `_notice.IsVisible = true` — after any prior reading, errors are completely invisible. Root `ReaderTab`/`DockPanel` also has `Background = null` (non-hit-testable empty area when idle), and `OnFileDragOver` (`:409`) calls `TryGetFiles()` on every mouse move instead of checking `Contains(DataFormat.File)` and reading via `IStorageFile.OpenReadAsync()`.
     - `Ui/ExportTab.cs:103-108, 348-355`: the `"Read"` button ignores `ChosenVoice` (speaks Tune's default instead) and `SetBusy(true)` leaves `read`, `load`, `useReader`, and the pickers enabled during an active export.
     - `Ui/PronunciationsTab.cs:253-261, 282`: `ExportAsync` calls `SettingsFile.Write` (sibling `.new` temp file) without `SnapDocumentGrant.EnsureWritableAsync`, **failing inside Flatpak and tray-opened Snap document portals**; `ImportAsync` uses `TryGetLocalPath` instead of `OpenReadAsync()`.
     - `Ui/PronunciationsTab.cs:296-312, 360-377, 386-399`: `ImportFrom` clones unvalidated rule objects; a non-string `Replace`/`Notes` or non-bool `Enabled`/`WholeWord`/`CaseSensitive` throws `InvalidOperationException` inside `RebuildList` (`:360`, no `try/finally`), **permanently wedging `_rebuilding = true`** (and `ShowSelected` has the same unguarded `_loading = true`).
     - Fix: add `ShowNotice()` + `Background = Brushes.Transparent` + `OpenReadAsync()` in `ReaderTab`; pass `ChosenVoice` and disable all action controls in `ExportTab.SetBusy`; use `OpenWriteAsync()`/`OpenReadAsync()` in `PronunciationsTab`; validate/coerce rule fields and wrap `_rebuilding`/`_loading` in `try/finally`.

120. **Reader keyboard seek (item 46) does not work in Avalonia 11.3, and history / Sample / drop / Read fail `"busy"` while speaking.** Re-checked.
     - `Ui/ReaderTab.cs:60, 115-121, 369-375`: Avalonia 11.3 `SelectableTextBlock.OnKeyDown` handles only Ctrl+C and Ctrl+A — it has no caret and ignores arrow / Shift+arrow keys, so a keyboard user cannot move to a word. Even at EOF, `_sliceStart + local == _document.Length` is rejected by `DaemonServer.Seek` and discarded.
     - `Ui/ReaderTab.cs:382, 393`, `Ui/VoicesTab.cs:271-276`: `ReadHistoryAsync`, `SpeakTextAsync`, and `VoicesTab`'s `Sample` send `RequestVerb.Speak`, which fails with `"busy (Speaking)"` whenever anything is playing (discarded silently by `ReadHistoryAsync` and `Sample`); replaying a history item also appends a duplicate row to `_history`.
     - Fix: use a read-only `TextBox` (or explicit keyboard word/sentence navigation) and clamp seek offset to `_document.Length - 1`; use interrupting `RequestVerb.Seek` (`Offset = 0, Text = ...`) instead of `Speak`, surface errors, and deduplicate `_history`.

121. **`VoicesTab` immediately wipes every error, refusal, and calibration notice, and destroys active download progress on tab switch or search.** Re-checked. `Ui/VoicesTab.cs:148, 400-401, 415-416, 454-474`: `UseAsync`, `RemoveAsync`, and `InstallAsync` set `_status.Text` (refusals, download errors, background calibration notices) and then immediately call `await RefreshAsync()`, which unconditionally overwrites `_status.Text` with `"{n} installed, {m} available"`. Separately, switching tabs (`AttachedToVisualTree` → `RefreshAsync` → `Render`) or typing in `_search` clears `_available.Children`, detaching the live `ProgressBar` and `"Downloading…"` button while updates continue posting to orphaned controls. Fix: set `_status.Text` *after* `RefreshAsync()` (or pass a `statusOverride`), and keep active download state as fields re-bound in `AvailableRow`.

122. **SpeechD `STOP`/`PAUSE` still blocks across multi-chunk neural synthesis (item 55 upgraded).** Re-checked. `SpeechD/SpeechdModule.cs:738, 826`: `SendAudio` and `HoldLeadingSilence` still use synchronous blocking `Read`. Because `DaemonServer.Render.cs:148-152` + `RenderWav.cs:120` emit the 44-byte WAV header *before* chunk 1 synthesizes, once chunk 1 flushes, `SendAudio` blocks synchronously for the entire 0.5–3+ s CPU synthesis of chunk 2, 3, ... without polling stdin for `STOP`/`PAUSE`. Higher user impact for Orca than originally estimated in 2026-11-09. Fix: poll `{ stdin_fd, child_stdout_fd }` with `poll(2)` (or wrap reads with `AwaitAside`).

---

## 2. Reconsidered & carried-forward items from 2026-11-09

Every item from `CODE-REVIEW-2026-11-09.md` that is still open or partially fixed, with updated assessment after 0.3.0:

- **Item 15 (Partially fixed — low):** `BoundaryPlanner` and `TextCap` step back off low surrogates, but `Core/Session/SpeechSession.cs:530` (`text[startOffset..]`) still does not guard direct Core callers. 2-line fix.
- **Item 24 (Partially fixed — medium):** Tune tab added `_voiceTouched`/`_togglesTouched`, but see **#138** (`ResetAsync` forgets `_togglesTouched = false`; `RefreshVoicePickerAsync` clears `_voiceTouched` after `await`; no UI test).
- **Item 28 (Still open — reconsider design):** `SpeechdModule.cs:425-451, 482` still leaves `RenderLanguage = null` when no voice resolves. **Reconsideration:** do *not* blindly apply the 2026-11-09 suggestion — speechd sends `language=en-us` as a session default (`VoiceList.cs:262-269`), so forwarding it when `pick == null` would override a user's configured non-English Supertonic language. Fix the inverse bug instead (**#139**: when a named voice *does* resolve, e.g. `supertonic-F3-de`, pass its language to espeak fallback/`CHAR`/`KEY`).
- **Item 29 (Still open — low):** `RenderHost/Program.cs:77, 87-90, 94-106, 348` untouched (control `"stop"` reports done; unknown `--format` writes WAV). Still dead from Launcher, still a CLI trap.
- **Item 39 (Partially fixed — medium):** The 3 old typos in `INSTALL.txt` were fixed, but 0.3.0 left `INSTALL.txt` (`pack-tar.sh:883-1163`) stale again: omits `vst-speechd` from the binary list (`:889-902`), omits Export/About tabs (`:893`), lists only 2 shortcuts (`:957-966` & `install.sh:1193`, omitting all 6 new 0.3.0 hotkeys), says Supertonic is English-only (`:996`), counts 30 vs README's 35 Piper languages (`:1171`), and omits the AT-SPI note (**item 111**).
- **Item 42 (Partially fixed — medium):** Core emits `Notice`, ReaderTab shows it, TrayIcon keeps it past `Idle`. Still missing: `DaemonServer.OnSessionEvent` (`:1845-1849`) logs `Error` but **never logs `Notice`** to `daemon.log`, and there is still no audible cue when the window is closed.
- **Item 44 & 110 (Still open — medium, wider scope):** Wayland AutoCopy still has no UI-focus guard (re-reads our own window), **and** X11's `OwnerIsThisProcess` is broken too (**#130** — checks daemon PID instead of `vibesupertonic-ui`'s PID). Fix X11 immediately via attached UI subscriber PIDs; add a UI-focus signal for Wayland AutoCopy.
- **Item 45 & 111 (Partially fixed / Still open — medium):** `AutomationProperties.SetName` is still completely missing from `Ui/ExportTab.cs:45-58` (excluded from agent 2D), and the AT-SPI absence note (**item 111**) was never added to `INSTALL.txt` (worse, `RELEASE_NOTES.md:99` claims Linux screen readers can name the controls — see **#150**).
- **Item 46 & 101 (Partially fixed — high):** Broken in both halves — see **#120**.
- **Item 47 & 89 (Partially fixed — high):** Broken for Piper via `PruneAsync` and interleaved 2-file progress — see **#115** and **#124**.
- **Item 55 (Still open — upgraded to Fix First):** See **#122**.
- **Item 59 (Still open — low):** `DaemonServer.cs:497` (`ReadLineAsync` uncapped) and `:561` (`ReadToEndAsync` unbounded `StringBuilder`) unchanged. Easy defensive fix.
- **Item 65 (Still open — downgraded to low):** `TimeStretch.cs:64` 93 ms floor unchanged. Less noticeable on Supertonic (kept edge silences ≥150–250 ms keep chunks above 93 ms); mainly affects isolated short Piper utterances.
- **Item 66 (Partially fixed — medium):** Core engine/launcher hardening landed, but see **#144** (`BeginTemporaryChange` overwrites broken file; dead `catch` blocks hide broken JSON; transient AV lock poisons `_cachedMtimeTicks`; `Pronunciations` unhardened).
- **Item 68 & 90 (Partially fixed — low):** 4 of 7 fixed (with regression **#118**). Remaining 3: `Ui/DaemonClient.cs:326-336` undisposed `Process` (plus `TrayIcon.cs:410` and `RenderHost/Program.cs:236, 329`), `SpeechD/LineReader.cs:145-175` quadratic long-line scan, and `SpeechdModule.cs:426` `_installed.Read()` walking 2 directories on every neural `SPEAK`.
- **Item 69 (Partially fixed — low):** Down from ~1,400 to 24 Linux warnings. Only **2 product warnings** remain: `Daemon/PortalCopyKey.cs:178` and `Daemon/Tray/UpdatePrompt.cs:54` (`CS0618` obsolete `Tmds.DBus` `AddMatchAsync` overload). (Plus 9 `CA1416` in `spike/x11-freshness`, 3 `CS0665` in `ExportTests.cs`, 10 xUnit warnings, and 1 `CS0219` in `TestHarness/Program.cs:1493`.)
- **Item 73 (Partially fixed — low):** `CLAUDE.md:174` states 12 blocks, but 6 stale counts remain: `CLAUDE.md:20` ("six"), `TESTING-PLAN.md:17` ("11"), `pack-appimage.sh:14` ("six"), `check-composed-tree.sh:11` ("eleven"), `build/flatpak/*.yml.in:6` ("eleven"), `STORE-SUBMISSION.md:42` ("eleven").
- **Item 74 (Partially fixed — medium):** All 5 named in 2026-11-09 converted, but 3 early-exiting pipelines remain in `build/` under `set -euo pipefail` (`smoke-test.sh:140`, `smoke-test.sh:159`, `vst-autotune.sh:180-181`) plus `.github/workflows/build.yml:226` (`file ... | grep -q`).
- **Item 79 (Partially fixed — medium):** 8 of 9 test gaps closed; **UI tests** still do not exist (see **#153**).
- **Item 91 (Partially fixed — deferred):** `he` & `ar` espeak dicts shipped and verified; Hebrew neural voice stays blocked on an upstream model. (Minor: `build-espeak.sh:358-367` `--full-data` probe list omits `he` & `ar`.)
- **Item 94 (Partially fixed — high):** Never-run 4C bugs — see **#119** & **#120**.
- **Item 97 (Still open — deferred):** Voice per language chosen by script. Still the highest-value next feature once 0.3.0's bugs are fixed; pair with item 99's per-language pronunciation schema so settings only migrate once.
- **Item 99 (Partially fixed — high/deferred):** UI import/export has portal & crash bugs (**#119**); per-language rule sets deferred with item 97.
- **Item 100 (Partially fixed — low):** Bitrate choice done in Core/UI (missing `--bitrate` in `vst-ctl`); automatic splitting of >5 MB texts into chapter/block files remains open.
- **Item 109 (Still open — medium):** `WaylandNative.cs:304-316` still destroys unassigned offers in `DestroyReplacedOffers`, which will break AutoCopy on non-KWin compositors (wlroots/Sway/Hyprland) that split `data_offer` and `selection` across turns. Clean fix: enqueue destruction only inside `OnSelection`/`OnPrimarySelection` when overwriting a previous non-zero offer.

---

## 3. New bugs by area

### Core

123. **`SentenceChunker.CutSecondAtClause` ignores sentence breaks inside a re-glued multi-sentence second chunk and omits CJK soft marks.** Re-checked. `Core/Text/SentenceChunker.cs:192, 227-235`: when `SplitSentences(merged[0], 64)` produces 3 sentences `[S1, S2, S3]`, line 192 re-glues `S2 + S3` into `merged[1]`. `CutSecondAtClause` scans only `, ; : — –`, skipping the period at the end of `S2` — so it either cuts *mid-sentence* at a comma in `S3` (suppressing the sentence pause!) or leaves `merged[1]` uncut at 145+ chars (re-introducing the item 84 silence gap). Also misses CJK clause marks (`、，；：`) and curly `,” `, and `EndsSentence` (`:257`) omits French/German `»`. Fix: prefer a sentence break in `[lo..limit]` (or avoid re-gluing `lead[2..]` into `lead[1]` past `limit`), and add CJK clause marks + `”`/`»`.

124. **`ModelDownloader` 2-file progress interleaving, unchecked HTTP 206 `Content-Range`, sticky bad `.part`, and swallowed cancel in `VerifyAsync`.** Re-checked. `Core/Models/ModelDownloader.cs:110-122, 218-264, 315`:
     - `MaxParallelFiles = 2` downloads `.onnx` (60–137 MB) and `.onnx.json` (5 KB) concurrently into one `IProgress<DownloadProgress>`, jumping the progress bar to 100% when `.onnx.json` finishes and back to 1%. Also drops the final progress update when `f.Bytes == 0`.
     - HTTP `206` never checks `resp.Content.Headers.ContentRange?.From == have` (misaligned resume appends corrupt bytes, silent on empty-SHA256 JSONs).
     - When `resumed && d != expected`, `.part` is kept on disk, wedging single-source retries until manually deleted; on `416`, `.part` is deleted without an immediate byte-0 retry.
     - `VerifyAsync`'s `catch { return false; }` swallows `OperationCanceledException`, logging a false `"FAIL hash mismatch"` and trying the next mirror before noticing cancellation.
     - Fix: check `ContentRange.From == have`, delete `.part` on resumed mismatch, filter `catch` with `when (!ct.IsCancellationRequested)`, emit final progress after loop, and aggregate multi-file bytes for progress reporting.

125. **`Ssml.Strip` and `SsmlDocument.TryParse` mishandle UTF-8 BOM (`\uFEFF`) and apostrophe-bearing comments.** Re-checked. `Core/Text/Ssml.cs:60, 102`, `Core/Text/SsmlFragments.cs:326`: `SkipProlog` accepts `\uFEFF` (tested only for `IsDocument`), but `char.IsWhiteSpace('\uFEFF')` is `false`, so `Strip` and `TryParse` emit a stray `"\uFEFF"` fragment. And `Ssml.Strip` delegates `<!-- ... -->` to `TagScanner`, which tracks quotes — so `<!-- don't speak --><speak>Hello</speak>` fails `TagEnd` and is **read aloud**. Fix: handle `<!-- ... -->` explicitly in `Ssml.Strip` (matching `SsmlFragments.cs:274-281`) and skip leading `\uFEFF`.

126. **`Sonic.InsertPitchPeriod` infinite loop & OOM for very small or zero `StretchFactor`.** Re-checked. `Core/Audio/Sonic.cs:239-258`, `Core/Audio/TimeStretch.cs:55-58`, `Core/Synthesis/Piper/PiperRate.cs:134-135`: `TimeStretch.Stretch` never validates `factor > 0` and `PiperRateCalibration.Plan` returns an unclamped `StretchFactor`. When `0 <= factor < 1/(period+1)`, `newSamples` truncates to `0`, `ShiftInputLeft(0)` never advances, and the loop appends to `_outputBuffer` until OOM. Fix: validate `double.IsFinite(factor) && factor > 0` in `TimeStretch.Stretch`, clamp `StretchFactor` in `PiperRateCalibration.Plan`, and guard `Math.Max(1, newSamples)` in `Sonic`.

127. **Small Core edge cases.** CONFIRMED.
     - `Core/Export/ExportRunner.cs:298, 340`: caps `ffmpegErrors` at the *first* 20 lines (`if (Count < 20)`), so `ffmpegErrors[^1]` reports line 20 rather than ffmpeg's final fatal error when >20 lines are emitted. Keep a rolling last-20 window.
     - `Core/Audio/EdgeSilence.cs:49-50`: `(int)((long)sampleRate * keepLeadMs / 1000)` can overflow `int` for huge values; clamp in `long` against `pcm.Length`.
     - `Core/Session/SpeechSession.cs:405`: `Resume()` calls `_unpaused.Set()` without checking `_disposed` (throws `ObjectDisposedException` after `Dispose()`, unlike `Pause()`).
     - `Core/Text/Dehyphenator.cs:88, 113-135`: `word\u00AD\nrest` (soft hyphen immediately before newline) strips `\u00AD` at `:88` first and leaves `\n` (becoming `"word rest"` instead of `"wordrest"`).
     - `Onnx.Ort/OrtSynthesizer.cs:119`: `SampleRate => EnsureLoaded().SampleRate` still triggers a 380 MB model load if queried before synthesis; read `tts.json` directly as `PiperSynthesizer` does.

### Daemon & vst-ctl

128. **Subscriber detach never fires `UiAttachedChanged` or logs `"ui detached"`, and attach fires `UiAttachedChanged` too early.** Re-checked. `Daemon/DaemonServer.cs:540-568, 626-633, 1881-1885`: inner `finally` (`:565`) removes `id` from `_subscribers` before outer `finally` (`:628`) runs, so `:628`'s `TryRemove` always returns `false` — `"ui detached"` is never logged and `UiAttachedChanged` never fires (leaving the tray icon stuck in the "UI attached" state after closing the window, and also on slow-client drops at `:1881`). On attach, `:543` raises `UiAttachedChanged` before `_subscribers[id] = subscriber` at `:551`. Fix: raise attach after insertion, and funnel all three removals through one helper.

129. **Race between `PlanUtterance` (`engines.Select` + `_session.Options`) and `_session.Speak`/`Restart`.** CONFIRMED. `Daemon/DaemonServer.cs:957-971, 1441-1451, 1646-1650`, `DaemonServer.Render.cs:123`, `Daemon/Program.cs:479`: no lock spans engine selection, setting `_session.Options`, and starting the worker. Concurrent Orca `RenderAsync` or startup `SelectAtStartup` can swap `_engines._current` to Piper while `SpeechSession` holds `SupertonicOptions` (crashing the utterance silently), and `RefreshConfig` can overwrite `_session.Options` before the `LongRunning` worker snapshots it (`SpeechSession.cs:477`). Fix: serialize utterance setup + start (or pass `SpeechSessionOptions` and a pinned `EngineLease` directly into `Speak`/`Restart` and snapshot options under `_gate`).

130. **`X11SelectionSource.OwnerIsThisProcess` compares against the daemon's PID, never matching `vibesupertonic-ui`.** CONFIRMED. `Daemon/X11SelectionSource.cs:532-533` compares `_NET_WM_PID` against `Environment.ProcessId` (`vibesupertonicd`, which owns no X windows), because the code predates splitting `vibesupertonic-ui` into its own process. Self-capture protection on X11 PRIMARY, `ClipboardFallback`, and `read --clipboard` therefore never matches our own window. Fix: inject a `Func<int, bool> isOwnPid` from `DaemonServer` matching `Environment.ProcessId` or any attached `ClientKindUi` subscriber's PID.

131. **`X11SelectionSource.Decide` stalls 2 full seconds awaiting `CLIPBOARD TIMESTAMP` even on a fresh PRIMARY selection.** CONFIRMED. `Daemon/X11SelectionSource.cs:249-259`: when `ClipboardFallback` is on and a background `CLIPBOARD` owner is stalled or ignores `TIMESTAMP`, every fresh PRIMARY selection pays a 2 s wait even though `SelectionFreshness.Decide` ignores `clipboardStamp` whenever `stamp != _lastPrimary`. Also `_lastPrimary` (`:49`, a 16-byte struct) is accessed without locking. Fix: await `CLIPBOARD TIMESTAMP` only when `stamp == _lastPrimary`, and lock `_lastPrimary`.

132. **`PortalCopyKey` swallows denial errors, re-pops the permission dialog immediately, and leaks D-Bus `Connection`s.** CONFIRMED. `Daemon/PortalCopyKey.cs:89-103, 117, 130-158`, `WaylandSelectionSource.cs:325-330`: after a denial, the next press simultaneously launches `SetUpAsync` (re-popping the dialog) and returns `Pending: false` (so `WaylandSelectionSource` discards the error message). Failed/revoked `Connection` instances are never disposed, leaking a D-Bus socket fd each time. Fix: dispose `Connection` on failure/drop, implement `IDisposable`, and separate showing `_setupFailure` from re-prompting.

133. **`DaemonServer.StepRate` drops per-utterance `--voice`/`--lang`, skips `Preparing`, and can play an audible blip while paused.** CONFIRMED. `Daemon/DaemonServer.cs:1623-1655`: `StepRate` restarts with `Voice = null, Language = null` (reverting an explicit `--voice`/`--lang` reading mid-passage to daemon defaults); returns without restarting when `State == Preparing` (`LastBoundary == null`); and `RestartAt(..., keepPaused: true)` calls `_session.Pause()` *after* `_session.Restart()` has already released `_unpaused` and started the worker. Fix: remember active `(Voice, Language)`, restart at offset `0` in `Preparing`, and add `bool startPaused` to `SpeechSession.Speak`/`Restart`.

134. **`VoiceInstallAsync` writes background calibration progress to a closed/reused socket writer, and `VoiceRemove` leaves deleted loaded Piper voice cached in memory.** CONFIRMED. `Daemon/DaemonServer.Voices.cs:377, 392-420, 468-478`, `EngineRoutingSynthesizer.cs:275-276`: `StartCalibration` writes to `writer` 7–47 s *after* `VoiceInstallAsync` sends its terminal reply and returns to `ServeAsync` (racing unsynchronized on persistent sockets); `Config(voice.Id)` runs before `Invalidate()`; and `VoiceRemove --force` deletes the active idle Piper voice on disk without clearing `_engines._currentPiperVoice`, so a reinstall keeps serving the old deleted session. Fix: log calibration progress to `DaemonLog` instead of `writer`, call `Invalidate()` first, and unload the removed voice id in `EngineRoutingSynthesizer`.

135. **`Snapshot()`, `DiagnosticsSnapshot()`, and `ConfigSnapshot()` ignore `--voice`, and `SelectAtStartup` logs misleading `"'M1' is not installed"` on every default start.** Re-checked. `Daemon/DaemonServer.cs:1008, 1311, 1363` pass `(null, null)` to `_config.Utterance(...)` instead of `(_options.VoiceOverride, _options.LanguageOverride)`. `EngineRoutingSynthesizer.cs:204-205` checks `requested is { MayBePiper: true }` — which is `true` for bare `"M1"` (`VoiceEngine.Unspecified`) — logging `"engine: 'M1' is not installed; supertonic instead"` on every default boot. Fix: pass overrides to `Utterance(...)`; check `requested is { Engine: VoiceEngine.Piper }`. Also propagate `engineNote` from `StartSpeaking` (`:1817, 1826`) and `Toggle` (`:1702`), and fix the misleading `"the reading has finished"` message at `:1490` when `SentenceTarget` returns null mid-utterance.

136. **`CtlArgs` silently accepts `render`-only flags on other verbs and has three small CLI gaps.** CONFIRMED. `Core/Ipc/CtlArgs.cs:86, 128-191, 234`, `Ctl/Program.cs:185-193, 930`:
     - `vst-ctl speak --rate 50 "hi"` or `vst-ctl read --rate 50` exits 0 and silently speaks at normal speed (restrict `--rate`, `--volume`, `--marks`, `--out`, `--format` to `render`).
     - `vst-ctl render "hi" --format aac --out foo.aac` bypasses the `.aac` refusal; `--out foo.ogg` (without `--format`) silently writes WAV bytes into `.ogg`.
     - `vst-ctl render "hi" --out x.mp3` checks `FfmpegDetector` *after* autostarting the daemon and sending `Render`; `vst-ctl speak --help` fails as unknown option (`--help` checked only at `args[0]`); `seek` offset parse omits `CultureInfo.InvariantCulture`.

137. **Small Daemon & Tray defects.** CONFIRMED / PLAUSIBLE.
     - CONFIRMED: `Daemon/Tray/TrayIcon.cs:164-168, 481-500, 583-586`: `FollowWatcherAsync` loops every 15 s forever after `DisconnectedAsync` fires (can spam logs or overwrite lost-bus `Status`); `:410` leaks `Process` from `OpenWindow`; `:697-703` does not dispose `_clicks`.
     - PLAUSIBLE: `Daemon/InstallWatch.cs:113-124`: `BrokenLaunchers` splits `Exec=` on space and checks `program[0] != '/'`, skipping quoted paths with spaces that Batch 4's `install.sh`/`keybindings.sh` now write (same class as item 41).
     - PLAUSIBLE: `Daemon/Interop/WaylandNative.cs:500-502`: treats `poll() < 0` (`EINTR`) as a capture timeout instead of retrying on `EINTR`.

### SpeechD, RenderHost & UI

138. **TuneTab remaining state & persistence bugs (item 24 follow-ups).** Re-checked. `Ui/TuneTab.cs:236-247, 500-516, 710-760, 916-923`, `Ui/SettingsFile.cs:61, 105-106`:
     - `ResetAsync()` (`:756`) calls `_state.Discard()` but **never clears `_togglesTouched`** — resetting "All voices" leaves stale unsaved checkbox/provider edits on screen and writes them back on next Save.
     - `RefreshVoicePickerAsync()` (`:509`) clears `_voiceTouched = false` *after* `await _client.SendAsync(Voices)`, discarding a voice chosen while the RPC was in flight.
     - `"Save & test"` (`:236-247`) ignores `SaveAsync()` validation/write failures and speaks old settings (and fails `"busy"` on double-click).
     - `SettingsFile.String` (`:105-106`) calls `GetValue<string>()` without catching `InvalidOperationException` (unlike `Number`/`Bool`), which inside `RefreshAsync` leaves `_loading = true` permanently (no `try/finally`).
     - `ClearScopeAsync` (`:710-726`) forgets `_state.Discard()`; `SaveAsync` (`:916-923`) writes global toggles even when `!_togglesTouched` (clobbering external/script edits); clicking `"Re-measure this machine"` twice runs two concurrent sweeps (`:969-1023`); `SettingsFile.Write` (`:61`) uses a fixed `.{name}.new` temp name.

139. **SpeechD edge cases.** CONFIRMED.
     - `SpeechD/SpeechdModule.cs:414-451, 482`: when a client picks a named voice (`synthesis_voice=supertonic-F3-de`) alongside session default `language=en-us`, neural `SPEAK` speaks German, but espeak fallback and `CHAR`/`KEY` echo use `_language` (`en-us`) instead of the named voice's language.
     - `SpeechD/LineReader.cs:178-185`: `Readable(fd)` checks `POLLIN` only, ignoring `POLLHUP`/`POLLERR`, so pipe EOF with an empty buffer is missed while waiting in `AwaitAside` if `speech-dispatcher` crashes.

140. **UI performance, display & RenderHost hygiene.** Re-checked / CONFIRMED.
     - **Re-checked (perf):** `Ui/ReaderTab.cs:291-304`: `Reslice()` tests `_offset < _sliceStart + ReslicMargin`, which is **always true** for every word in the first 3,000 characters (`_sliceStart == 0`) — reallocating `_document.Substring(...)` and resetting `_text.Text` 3–4×/s for 100% of normal documents under 3,000 chars! Guard left edge with `_sliceStart > 0 && ...` and right edge with `_sliceStart + WindowChars < _document.Length && ...`.
     - `Ui/Tabs.cs:90`: `StatusTab` prints `"0 threads"` when `IntraOpThreads == 0` (unlike `TuneTab.cs:482`'s `"auto"`).
     - `Ui/ExportTab.cs:88-91, 215`: `_bitrate` flashes visible on initial WAV load before async refresh; `LoadFileAsync` allocates a 10 MB LOH `char[]` regardless of file size.
     - Multi-sentence status/notice labels across `ReaderTab`, `TuneTab`, `ExportTab`, `PronunciationsTab`, `VoicesTab` omit `TextWrapping = TextWrapping.Wrap` and clip horizontally; `MainWindow.cs:331` toolbar buttons discard error replies.
     - `RenderHost/Program.cs:236, 329`: undisposed `Process.GetCurrentProcess()` per bench/synth run; `:619, 660` reads 4-byte RIFF FourCCs with UTF-8 `BinaryReader.ReadChars(4)` (can desync on non-ASCII chunk IDs); `:346, 370-372` can spin if `Speak` finishes before `"pause"` is read.

### Windows Engine, Launcher & shared `SupertonicSdk.cs`

141. **`SupertonicSdk.cs` (shared Linux + Windows): crippled DirectML→CPU fallback, leaked `SessionOptions`, and 2× optimization on read-only installs.** Re-checked. `Engine/Synth/SupertonicSdk.cs:626-672, 768-773, 952-1026`:
     - When `AppendExecutionProvider_DML` catches and falls back to CPU (`:978-982`), execution stays in the `if (useGpu)` branch with `EnableMemoryPattern = false` and `EnableCpuMemArena = false` (permanently disabling ORT's CPU memory arena/pattern on top of skipping `OptimizedGraphCache`). Fix: dispose `opts`, set `useGpu = false`, fall through to the CPU cached branch.
     - `OptimizedGraphCache.Load` (`:626, 646, 664`) and `LoadTextToSpeech` (`:967`) never dispose `SessionOptions` on the happy path, and partial `InferenceSession`s leak if a later model or `LoadTextProcessor` throws.
     - On a read-only install (e.g. `Program Files`), `OptimizedGraphCache.Load` runs `ORT_ENABLE_ALL` once while failing to write `temp`, then runs `ORT_ENABLE_ALL` a **second time** in `plain` (8 optimizations per start). Check writability before creating the first session.
     - In the `#else` (Linux) GPU branch (`:1003-1005`), `gpuActive` is never set `true` (discarded today, trap for future callers).

142. **Windows all-users registration gaps.** CONFIRMED.
     - `Launcher/Registration.cs:169-218`: when a non-elevated user chooses "All users" from a folder inside `C:\Users\...`, `RelaunchElevated` runs a consoleless `WinExe` child whose profile warning vanishes, and the parent skips its own warning because `hklmDoneByChild` is `true`.
     - `Launcher/DataPaths.cs:26`, `Registration.cs:334`, `Checks.cs:412`: unlike Engine's `DataPaths.cs:47-60` (HKCU then HKLM), Launcher checks HKCU only — so a second user account sees false red `"NO voices"` / `"missing"` errors in Status even while SAPI works via HKLM; conversely, `ScopeCheck` always returns `Ok: true` and never detects a moved install whose HKLM path is stale.

143. **`StatusTab.RepairAllAsync` and `--repair` call `Registration.Register()` up to 5× consecutively (and VC++ x86 twice).** CONFIRMED. `Launcher/Ui/StatusTab.cs:212-252`, `Launcher/Program.cs:322-336`, `Checks.cs:266-431`: five checks share `Registration.Register()` as their `Repair` delegate with no deduplication — declining the scope prompt or UAC once pops it up **five times in a row**, and accepting runs registration four redundant extra times. `StatusTab.ConfirmConsent` (`:221`) also hardcodes title `"Install the .NET runtime?"` even for Visual C++ runtime. Fix: deduplicate by a `RepairKey` per repair pass and derive consent title from `r.Title`.

144. **Windows broken `settings.json` remaining gaps (item 66 follow-up).** CONFIRMED.
     - `Launcher/EngineSettings.cs:253, 316-322`: `BeginTemporaryChange` (used by Benchmark, Sweep, Export, and `--repair` auto-sweep) calls `Load()` → returns defaults → `Save()`, overwriting a broken `settings.json` with defaults (inconsistent with `--set`'s refusal).
     - `Checks.cs:88-94`, `InferenceReport.cs:78-86`: dead `catch` blocks around `EngineSettingsRegistry.Load()` (which swallows parse errors) hide broken JSON from Status and `--config`.
     - `Engine/Settings/EngineSettings.cs:196-201`: `EngineSettingsCache.Resolve()` advances `_cachedMtimeTicks` even on transient `IOException`/AV lock, permanently skipping a valid newly saved file until the next save moves mtime.
     - `Engine/Settings/Pronunciations.cs:58-69` & `Launcher/Pronunciations.cs:54-59`: still use delete-then-move and drop all rules to empty on transient read/JSON error.

145. **`Launcher/EngineSettings.cs` defaults, migration & extension-data bugs.** CONFIRMED. `Launcher/EngineSettings.cs:21, 85, 245, 382-396, 456, 519`, `Launcher/Ui/TuneTab.cs:100-102`:
     - `ResetToDefaults()` saves `new EngineSettings()` with `EngineSpeed = 1.05f` at `SchemaVersion = 8`, bypassing schema 3's `1.0f` and contradicting `TuneTab` (which locks `_engineSpeed` to `1.00x`).
     - Legacy registry upgrade (`:456`) sets `schema = fileExists ? s.SchemaVersion : 0`, discarding the `SchemaVersion` that `ReadFromLegacyRegistry` preserved at `:614`.
     - A Linux-created `settings.json` (which has no `SchemaVersion` key) deserializes as `SchemaVersion = 0` on Windows, triggering schema-0 migrations that overwrite `UseDirectML`/`EngineSpeed` and wipe `PerVoice`.
     - `IsEffectivelyGlobal` (`:382-396`) prunes `PerVoice` entries even when `pv.Extra` holds unknown keys from another host/version.

146. **Smaller Windows Engine, Launcher & TestHarness defects.** CONFIRMED.
     - `Engine/SapiEngine.cs:569-587`: returns on `StreamPcm` failure without cancelling `speakCts`, leaving the prefetched `StartSynth` task running and holding `_ttsGate`.
     - `Launcher/Ui/TuneTab.cs:334`: `"Test voice"` speaks the global default voice instead of the voice chosen in `_scope` when editing a per-voice scope.
     - `Launcher/Export/SapiFileRender.cs:57-58` logs `DML=off` when `ForceDirectML` is unchecked even while `snapshot.UseDirectML` is `true`; `MfAudioEncoder.cs:43-46` leaks `reader` outside `try/finally` if `MFCreateSinkWriterFromURL` throws.
     - `TestHarness/Batch5Cases.cs`: `B5_BrokenSettings` (`:316-326`) fails if run standalone (depends on `B5_DefaultLanguage` having run); cases mutating `settings.json` lack `try/finally` `c.Restore()`; `B5_TierBMigration` (`:831-836`) and `B5_CeilingMigration` (`:867-872`) redirect stderr without reading it asynchronously (pipe deadlock / broken 60 s timeout).

### Build scripts, Packaging & CI

147. **`appimage-speechd.sh` mutates `~/.local/bin/vst-speechd` on `--check` and `--remove`.** Re-checked. `build/appimage-speechd.sh:71-74` unconditionally runs `ln -sfn "$APPIMAGE" "$bindir/vst-speechd"` before passing `"$@"` to `speechd-install.sh`. Running `--check` silently clobbers an existing Flatpak/AppImage symlink and makes `--check` falsely report `"it exists: yes"` (unlike `sandbox-setup.sh:169-171`, which guards on `--check`/`--remove`). Fix: skip symlink creation when `--check` or `--remove` is in `"$@"`.

148. **`.github/workflows/release.yml` breaks `workflow_dispatch`, leaves heading/`---` in release body, and `git tag` docs strip all Markdown headings from tags.** Measured & Re-checked.
     - `release.yml:78` passes `tag_name: ${{ github.ref_name }}`, which on `workflow_dispatch` is `Dev`/`main`, not `v<version>`; `:11` defaults `inputs.version` to `'0.1.0'`.
     - `release.yml:59-64` includes `# VibeSuperTonic vX.Y.Z` (duplicating GitHub's release title) and appends `---` before breaking.
     - **Measured (`git show --no-patch v0.3.0`):** `CLAUDE.md:554` and `docs/RELEASING.md:114` run `git tag -a` without `--cleanup=verbatim`, so Git stripped `# VibeSuperTonic v0.3.0` and every `## ...` section heading from the `v0.3.0` tag message, merging all bullet lists together. Fix: add `--cleanup=verbatim`.

149. **CI & packaging gaps.** Re-checked / CONFIRMED.
     - `.github/workflows/build.yml:515, 607`: `snap` and `flatpak` omit `parity` from `needs: [pack, linux, speechd, smoke]`, so a Piper phoneme regression does not block `snap` publishing to `edge`.
     - `.github/workflows/flathub.yml:31-40`: `paths:` omits `global.json`, `build/desktop/**`, and `piper-voices.json`.
     - `VibeSuperTonic.slnx:8-14`: omits `VibeSuperTonic.RenderHost.csproj` (compile errors in RenderHost surface only during `pack-zip.ps1`).
     - `build/pack-snap.sh:513`: `kill "$xvfb_pid" 2>/dev/null` lacks `|| true` under `set -e` (same bug as item 37, aborting silently before `die` if Xvfb already exited).
     - `build/fetch-models.ps1:209, 218-233`: calls `Move-Item $tmp $target -Force` *before* `Test-File` verifies hash/size and never deletes `$target` on failure.
     - `build/pack-zip.ps1:107-116` / `build/check-zip-tree.ps1:101-103, 148`: still ships `DirectML.Debug.dll` (also in `WINDOWS-PLAN.md:752`), checks only `models\` rather than whole-tree `*.onnx`, and discards `$stderr.Result` on `NO OUTPUT`.
     - `build/vst-autotune.sh:104, 180-185`: checks CUDA only, failing on Intel OpenVINO and AMD WebGPU installs.
     - `build/budget-sabotage.sh:45`: unquoted `$tarball` word-splits on spaces; `build.yml:62-93` publishes Windows projects twice.

---

## 4. Documentation & release-note drift

150. **Factual errors in `RELEASE_NOTES.md` (v0.3.0).** Re-checked.
     - `:95-96`: `".aac files are real AAC, not MP4 under the wrong name."` — **false**; 0.3.0 dropped `.aac` and refuses `--out *.aac` (bundled ffmpeg has no `adts` muxer).
     - `:63`: `"Five new hotkeys, all on Ctrl+Alt"` above a **6-row** table.
     - `:99` (under Linux `## The window`): `"Screen readers can name the controls."` — **false on Linux** (Avalonia 11.3 has no AT-SPI; Windows UIA only).
     - `:110-111` (under `## Windows`): claims SSML `<emphasis>` works; SAPI's SSML parser drops `<emphasis>` (only legacy SAPI XML `<emph>` reaches `EmphAdj`, per `WINDOWS-PLAN.md:770-771`).

151. **Major `README.md` contradictions & 0.3.0 drift.** Re-checked.
     - `:106, 129`: claims `sudo snap refresh vibesupertonic` works while running and auto-switches `"after five quiet minutes"` — **directly contradicts** `docs/STORE-SUBMISSION.md:219-251` and the code (`SnapRefreshWatch` was deleted; `UpdatePrompt` prompts the user instead).
     - `:86, 186, 202-215`: documents only **2 hotkeys**, omitting all 6 new 0.3.0 hotkeys, new `vst-ctl` verbs, tray "Pause or resume", and `./install.sh --autostart`.
     - `:215` says Linux window has 5 tabs (actual **7**, omits Export & About); `:274` says Windows Control Panel has 6 tabs (actual **8**, omits Pronunciations & Export).
     - `:110, 232, 274, 323`: claims Windows speaks `"English only"` (actual: all 31 `SupertonicLanguages.All`).
     - `:93` omits OpenVINO & WebGPU; `:107` claims `"No pitch control"` (Windows added SAPI pitch); `:177` says AppImageHub review pending (merged); `:226, 229` still ask about Flatpak KDE/Wayland & Flathub screenshots (already done); `:302` says `"more than 1,300 tests"` (now 2,237).

152. **Other doc, comment & UI-copy drift.** CONFIRMED.
     - `docs/RELEASING.md:69-70, 89-94, 151-152, 183`: old AppImage cache/hash (`dist/build-linux`, `156f4bdb`), old "overwrite generated release notes" step, missing LGPL in snap licence, lists non-existent `status.png`/`pronunciations.png`.
     - `CLAUDE.md:20, 167, 178` ("six assertions", "three binaries"), `:441` contradicts `:511` on `<VstVersion>`, `:507` still cites `0.2.19`.
     - `docs/STORE-SUBMISSION.md:42` ("eleven"), `:248` (`SnapRefreshWatch remains` — deleted), `:294` ("three negative controls" — now four); `docs/TESTING-PLAN.md:16-19, 336` (old test/assertion/job counts).
     - `build/desktop/io.github.hananel_hazan.VibeSuperTonic.metainfo.xml:54, 116-118`: only 2 hotkeys, stale "provisional 0.3.0 under development" comment.
     - `Ui/FirstRunView.cs:78-90` & `Ui/Tabs.cs:182` ("The two keys", "no autostart" / "nothing starts at login"); `Core/Settings/SettingsReset.cs:80` ("the two checkboxes" vs 3); `Daemon/HostConfig.cs:89` XML doc says `InterChunkSilenceMs` default 200 (actual 0); `build/aur/` and `build/winget/` still at `0.2.18`.
     - Also note `SpeechRate.DefaultCeiling = 1.05f` reduces default Supertonic max pace from `2.6×` to `2.1×` (clamping Orca `SET RATE 100` unless the user raises `RateClampCeiling`) — intentional trade-off, worth one line in `INSTALL.txt`.

---

## 5. Test gaps worth closing

153. **Test gaps exposed by 0.3.0 regressions:**
     - **No automated tests for `VibeSuperTonic.Ui`** (item 79 leftover) — would have caught #24, #119, #120, #121, #138. Even logic-level unit tests on extracted view/state helpers (`PronunciationsTab.ImportFrom`, `TuneTab` pending-toggle/reset state, `ReaderTab.Reslice` window math) need no X server.
     - **No `PiperVoiceInstaller` cancel-then-resume test** or **`ModelDownloader` 2-file progress test** (missed #115, #124).
     - **No daemon tests** for `ReadSelection` triggering `ProviderSwitchingSynthesizer.ReevaluateWhenIdle()`, or `UiAttachedChanged` on subscribe disconnect (missed #114, #128).
     - **No unit test project for `VibeSuperTonic.Launcher`** (CLI parser, `EngineSettings` migrations/reset, `Checks` deduplication — missed #117, #142–145), and no TestHarness case for live `SPVES_VOLUME` or standalone `B5_BrokenSettings`.
     - `spike/speechd-s4-install/payload-sabotage.sh` has no sabotage case for dropping `he`/`ar` dictionaries added in `check-speechd-payload.sh`.

---

## 6. Checked and found sound

- `SentenceChunker.ChunkWithOffsets` + `Align` invariant across `CutSecondAtClause` and CJK splitting (no non-whitespace dropped or invented).
- `SpeechSession` word-boundary frame alignment with `EdgeSilence.Trim` and `CutSecondAtClause` (trim + stretch happen before `PlanChunk`; `streamFrame` and `WriteSilence` share the exact gap predicate); `Pause()` in `Preparing` and `RendererStopTimeout` teardown.
- `KnobRanges.cs:29` `Math.Round(value, 6)` handling of `1.05f` float widening.
- `ProtocolJson` NativeAOT source-generation coverage of all new 0.3.0 verbs and fields.
- All 26 GitHub Actions `uses:` pins (full 40-char SHAs) and workflow `permissions:` blocks; `global.json`; `check-piper-catalog.py` (65 voices, all hashed with licences); `models-manifest.json` (16 files, pinned hashes/sizes/3 mirrors); `SpeechD` missing-dict fallback, `CHAR`/`KEY` echo, `HandleInit` error reply, and SIGTERM `StopProcess`.

---

## 7. Post-v0.3.1 bug hunt (2026-12-01, items 154–164)

Read-only audit of `v0.3.1` Batch 1 (`5ffb10e..3df47f2`) and surrounding paths. Numbering continues at **154** so earlier item references stay intact. All items below were verified directly in live source.

### High severity

154. **Fixed in `v0.3.1` pre-push hotfix (2026-12-01) — Batch 1 regression (`#133` × `#120`): `DaemonServer.Seek` inherits the interrupted utterance's `_activeVoice`/`_activeLanguage` onto brand-new utterances.** Re-checked. `Daemon/DaemonServer.cs:1731-1744` applied `_activeVoice`/`_activeLanguage` whenever `!idle && NonBlank(request.Voice) is null` without checking `request.Text is null`. Fixed to inherit active voice/language only when `request.Sentences is not null || request.Text is null`, verified with `UtterancePipelineTests.Seek_with_new_text_does_not_inherit_interrupted_voice_or_language`.

155. **Fixed in `v0.3.1` pre-push hotfix (2026-12-01) — `VoicesTab`: explicit `Foreground = null` hides licence text on all 55 non-NC voices.** Re-checked. `Ui/VoicesTab.cs:360, 616` initialized `TextBlock` with `Foreground = v.LicenceClass == "nc" ? Brushes.OrangeRed : null`, overriding Avalonia 11 theme inheritance. Fixed to omit `Foreground` unless `"nc"`, verified with `VoicesTabTests.VoicesTab_non_NC_licence_text_leaves_Foreground_unset_and_NC_uses_OrangeRed`.

156. **Linux native use-after-free on drain timeout in `OrtSynthesizer.Dispose()` and `PiperSynthesizer.Dispose()`, plus GPU `SessionOptions` leak.** Re-checked. `Onnx.Ort/OrtSynthesizer.cs:293-305` and `Onnx.Ort/PiperSynthesizer.cs:293-303` wait `_drained.Wait(DisposeDrainTimeout)` and deliberately skip `_drained.Dispose()` when `!drained`, yet unconditionally call `_tts?.Dispose()` / `_session?.Dispose()` underneath a still-running native `Run()` (Linux counterpart to Windows `#113`). Also `PiperSynthesizer.cs:263-275` leaks `SessionOptions` on the GPU happy path. Fix: dispose `_tts`/`_session` only inside `if (drained)` (matching `LazyAudioSink.Dispose()`), and wrap `sessionOptions` in `using var`.

157. **Snap tray-opened document portal I/O still fails on Batch 1 stream pickers, and `SnapDocumentGrant`/`ExportTab.ExportAsync` swallow/escape errors.** Re-checked. `Ui/PronunciationsTab.cs:349, 413`, `Ui/ExportTab.cs:258, 428-544`, `Ui/ReaderTab.cs:610`, `Ui/SnapDocumentGrant.cs:44-53`: Batch 1's `OpenReadAsync()`/`OpenWriteAsync()` fixes Flatpak, but a tray-opened Snap window (`snap.vibesupertonic_ctl`) still needs `org.freedesktop.portal.Documents.GrantPermissions` (read or read+write) before touching `/run/user/<uid>/doc/...`. `SnapDocumentGrant` also catches only `DBusException` (missing connect `IOException`/`SocketException`), and `ExportTab.ExportAsync` has `try/finally` with no `catch`, letting failures escape `async void`. Fix: add read/write `SnapDocumentGrant.EnsureAccessibleAsync(path, write)` catching `Exception`, call it before `OpenReadAsync`/`OpenWriteAsync` when `TryGetLocalPath()` is non-null, and add a `catch` block in `ExportTab.ExportAsync`.

### Medium severity

158. **Fixed in `v0.3.1` pre-push hotfix (2026-12-01) — `PronunciationsTab.ExportAsync` can truncate an existing file to 0 bytes; `TuneTab.ResetAsync` clears `_togglesTouched` on non-Global scopes.** Re-checked. Removed the post-`OpenWriteAsync()` early return in `Ui/PronunciationsTab.cs` (leaving only the `_status.Text` guard) and guarded `_togglesTouched = false` on `kind == SettingsScopeKind.All` in `Ui/TuneTab.cs:907`; verified with `PronunciationsTabTests.PronunciationsTab_ExportToFile_writes_JSON_even_if_statusSeq_advances_during_OpenWriteAsync` and `TuneTabAndSettingsFileTests.TuneTab_ResetAsync_non_Global_scope_preserves_unsaved_togglesTouched`.

159. **Incomplete `#112` & `#135` in `DaemonServer`: `TryOpen()` ordering, dropped `engineNote` in `RestartAtLocked`, and `--voice`/`--lang` ignored in `RenderAsync`.** Re-checked.
     - `Daemon/DaemonServer.cs:2082`: `StartSpeaking` calls `NotReadyToSpeak()` (`_sink.TryOpen()`) before checking `_session.State != SpeechState.Idle`, so a non-interrupting `Speak` while paused/between writes can drop/reopen the sink before failing `"busy"`. All three speak paths (`:1614, :1906, :2082`) also call `TryOpen()` *before* `PlanUtterance()` calls `_sink.Retune(sampleRate)`, immediately tearing down and deferring the real open onto the worker thread.
     - `Daemon/DaemonServer.cs:1910-1939`: `RestartAtLocked` discards `engineNote` (`out _`), dropping uncalibrated-Piper notices from all UI speak buttons after `#120` (and `StepRate` overwrites `Notice` instead of combining).
     - `Daemon/DaemonServer.Render.cs:110-121`: `RenderAsync` does not fall back to `_options.VoiceOverride` / `_options.LanguageOverride`.
     - Fix: check idle first in `StartSpeaking`, run `_sink.TryOpen()` after `PlanUtterance()`/`Retune()`, propagate `engineNote` through `RestartAtLocked`/`StepRate`, and fall back to daemon overrides in `RenderAsync`.

160. **Unlocked `HostConfig.Reload()` vs `ProviderSwitchingSynthesizer` race, and background Piper calibration resurrecting removed voice directories.** Re-checked.
     - `Daemon/HostConfig.cs:736-737` sets `_rawSettings = null` and calls `_scoped.Clear()` unlocked while `ProviderSwitchingSynthesizer.FallBackToCpu()`/`:563` `Unlatch()` call `HostConfig.SettingsFor()` on worker threads without holding `_configGate`/`_utteranceGate`. Fix: swap an immutable `(LinuxSettings, JsonObject?, ConcurrentDictionary)` snapshot atomically on reload.
     - `Daemon/EngineRoutingSynthesizer.cs:345-402` & `Core/Synthesis/Piper/PiperRate.cs:203-221`: `VoiceRemove` deletes `models/piper/<id>/` without cancelling an in-flight `StartCalibration` task; when calibration finishes, `TrySave()` recreates the directory and writes stale `calibration.json` (and `_calibration` is never cancelled on `Dispose()`). Fix: per-voice `CancellationTokenSource` cancelled in `ForgetCalibration` and `Dispose`, checking voice presence before saving.

161. **Batch 1 UI edge cases (`ReaderTab`, `MainWindow`/`DaemonClient`, `ExportTab`, UTF-16 surrogates).** Re-checked.
     - `Ui/ReaderTab.cs:325, 397-400, 457-500, 510`: soft-wrapped visual-line `End`/`Up`/`Down` lands on the next line's first character or skips lines; cross-slice Shift selection + `Enter` reads clamped `_sliceStart + _text.SelectionStart` instead of `Math.Min(_caretAnchor, _caretActive)`; `BringIntoView` calls `_text.Measure(new Size(0, ...))` when detached/before layout.
     - `Ui/MainWindow.cs:44, 225-244, 366-376` & `Ui/DaemonClient.cs:78-116`: `_verbNotice` never clears on reconnect/Preparing; initial failed connect/autostart never emits `ConnectedChanged(false)`, leaving `EngineOfflineBar` hidden.
     - `Ui/ExportTab.cs:148, 231-249, 424-499, 554-567`: `SetBusy` omits `_stopPreview`; `LoadFileAsync` lacks `_exporting` guard and `ChosenVoice`/`ChosenBitrate` are read after pre-render awaits.
     - `Ui/ReaderSlice.cs:22-30`, `Ui/ReaderNavigation.cs:19-20`, `Ui/ReaderTab.cs:353`, `Ui/ExportTab.cs:384`: UTF-16 surrogate pairs can be split during slicing, Left/Right stepping, or truncation.

162. **CI, AUR & packaging script defects.** Re-checked.
     - **Fixed in `v0.3.1` pre-push hotfix (2026-12-01):** `.github/workflows/build.yml:133-135` dropped hardcoded `LogFileName=results.trx` so all 4 Linux test projects emit distinct `.trx` files under `TestResults/`.
     - `build/aur/PKGBUILD:40-44` & `.SRCINFO:25-29`: all 5 `sha256sums` are `'SKIP'`; populate the 4 deterministic repo-file hashes and update the AppImage hash on release.
     - `build/sandbox-setup.sh:169-185` & `build/appimage-speechd.sh:72-80`: Flatpak `--help`/`-h` and unknown typo flags (e.g. `--chekc`) still clobber `~/.local/bin/vst-speechd` before `speechd-install.sh` validates args.
     - `build/vst-autotune.sh:104-112, 146-149, 202`: `nvidia-smi` fallback wedges autotune on `Provider=gpu` when `runtime/cuda` is not installed; raw `eval` on JSON values lacks `int()`/`float()` coercion; `write_provider` lacks `os.makedirs(d, exist_ok=True)`.
     - `.github/workflows/release.yml:35-38, 60, 83`: `workflow_dispatch` on a `v*` branch overrides `inputs.version` (missing `github.ref_type == 'tag'` check) and doesn't strip an optional leading `v`; `build/pack-appimage.sh:290` `AppRun --help` (`sed -n '3,25p'`) cuts off mid-sentence before the `pkill` command (`3,36p`).

163. **Windows `Launcher/Ui/ExportTab.cs`: `SoundPlayer.PlaySync()` freezes WinForms UI and leaks preview temp WAV on cancel.** Re-checked. `Launcher/Ui/ExportTab.cs:364-388` calls `player.PlaySync()` on the WinForms UI thread after `await Task.Run(...)`, freezing the Control Panel for 5–20 s; early return on `ct.IsCancellationRequested` (`:370`) or render exception skips the `finally` delete at `:384-387`. Fix: wrap render + off-thread playback in a single `try/finally` deleting `tempWav` and register `ct.Register(player.Stop)`.

### Low severity

164. **Small Linux Core, Daemon & SpeechD edge cases.** Re-checked.
     - `Core/Models/ModelDownloader.cs:252-337`: on single-source Piper downloads (0 mirrors), a resumed `206` `Content-Range`, length, or SHA-256 mismatch deletes `.part` and returns `false` instead of retrying from byte 0 (`have = 0; continue;` when `have > 0 && attempt == 0`, matching HTTP `416`).
     - `SpeechD/SpeechdModule.cs:858-873` & `SpeechD/LineReader.cs:185-197`: `poll(2)` loops omit `POLLNVAL` (`0x020`), risking a tight spin if a polled fd is invalid.
     - `Core/Session/SpeechSession.cs:384` & `Daemon/Program.cs:516-557`: `SpeechSession.Stop()` calls `_unpaused.Set()` outside `_gate` without a `_disposed` check; `Daemon/Program.cs` disposes `TrayIcon` before `DaemonServer` without unsubscribing events or nulling `_connection`.

---

## Suggested order (updated 2026-12-01)

1. **Patch release `v0.3.1` (Batch 1 + pre-push hotfix — packed & tagged locally, pending user test-drive & push):** Tracks 1A–1D (`#112`, `#114`–`#116`, `#119`–`#129`, `#130`–`#131`, `#133`–`#135`, `#138`–`#140` Linux UI, `#147`–`#153` Linux, `#45`, `#55`, `#69` Linux, `#73`–`#74`, `#39`/`#111`) plus pre-push hotfixes `#154`, `#155`, `#158`, and `#162` (`build.yml` `results.trx`).
2. **Release `0.4.0` — everything after `v0.3.1` folded into one release:** See [docs/0.4.0-PLAN.md](0.4.0-PLAN.md) for the full batch structure covering Windows catch-up (`#113`, `#117`–`#118`, `#141`–`#146`, `#149` Windows, `#163`, `#140` `RenderHost`, `#69` `TestHarness`), remaining Linux review & bug-hunt items (`#156`–`#157`, `#159`–`#162` remaining, `#164`, `#132`, `#136`–`#137`, `#109`, `#44`/`#110`, `#42`, `#100`, `#15`, `#29`, `#59`, `#65`, `#68`/`#90`), and the `0.4.0` feature pillars (`#97` voice per language by script, `#99` per-language pronunciations, `#84` Export/SpeechD/Windows/chunk-0 parity, Linux pitch shifting, MPRIS2 headphone/media controls, in-app Shortcuts + `GlobalShortcuts`/`Background` portals, AutoCopy clipboard restore, diagnostics bundle, and Reader paste/progress).
