# VibeSuperTonic v0.4.0

*Five offline neural speech engines on Linux and Windows: Supertonic 3, Piper + pure-C# Hebrew Phonikud, Kokoro 82M with exact word timestamps, Phonon 31M ultra-low-latency streaming, and BlueTTS V3 multilingual with offline voice cloning.*

```
VibeSuperTonic-0.4.0-linux-x64.tar.gz
VibeSuperTonic-0.4.0-amd64.snap           (built by CI)
VibeSuperTonic-0.4.0-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.4.0-x86_64.AppImage
VibeSuperTonic-0.4.0-win.zip
```

## Five offline neural engines (300+ downloadable voices)

- **No OpenRAIL-M lock-in.** Supertonic 3 is now optional. Fresh installs on both Linux and Windows can run purely on Apache-2.0 / MIT / permissive engines (Kokoro 82M, Phonon 31M, and permissive Piper voices) without downloading Supertonic.
- **Phonikud + Piper-VITS Hebrew (`piper:he_IL-shaul-phonikud`).** Pure-C# unpointed Hebrew diacritization and synthesis with zero `espeak-ng` dependency (~22.5× real-time on CPU), plus RTL Reader direction, Hebrew niqqud / geresh / gershayim word highlighting, and localized Hebrew cleanup labels.
- **Kokoro 82M timestamped (54 voices across 8 languages, Apache-2.0).** Warm English (US/UK), Spanish, French, Hindi, Italian, Portuguese, Mandarin Chinese, and Japanese voices with exact per-word `WordTiming[]` highlighting that stays aligned (<= 1 ms drift) across silence trimming, pitch shift, time-stretch, and resampling. Choice of FP32 or INT8 weights.
- **Phonon 31M streaming English (166 voices, Apache-2.0).** Ultra-low-latency streaming synthesis (~25 ms first 640 ms audio block, ~140 MB RAM, ~20–22× real-time on CPU) with click-free stateful streaming DSP (`StreamingChunkPostProcessor`), progressive word highlighting, and sub-100 ms mid-stream cancel/pause/rate response.
- **BlueTTS V3 multilingual & offline voice cloning (15 built-in voices, MIT acoustic/cloning graphs + OpenRAIL-M vocoder + CC BY 4.0 voices).** English, Hebrew, Spanish, Italian, German, and Russian (with Yiddish routed through Hebrew), seamless inline mixed Hebrew/English reading (powered by stripped Apache-2.0 `polyg2p` + optional lazy `RenikudPlus` Hebrew G2P), CFG guidance and step controls, and one-click offline voice cloning from a short audio sample (`reference_encoder.onnx`).

## Memory, speed, and zero-regression discipline

- **Per-engine GPU & thread policy with automatic CPU fallback.** Full-precision Kokoro, Piper, BlueTTS V3, and Supertonic 3 now run on CUDA (Linux GPU pack) and DirectML (Windows) whenever available and allowed by power settings, with automatic CPU fallback if GPU session creation or inference fails. CPU-only workloads (Phonon 31M, Kokoro INT8, Phonikud, and RenikudPlus) use an independent thread budget (4 threads on 8+ core CPUs) instead of inheriting Supertonic's GPU helper thread count.
- **Background startup preload & warmup.** The daemon loads and warms the active voice on a background worker right after binding its control socket (opt out with `--no-preload`), eliminating cold first-press ONNX and GPU kernel compile stalls while idle unload still releases memory when inactive. Wayland AutoCopy also silently restores a saved portal keyboard token at startup.
- **Bounded model RAM & idle unload.** All engines share one LRU memory budget (`MaxResidentModelMb`, default 2,560 MB on 64-bit / 750 MB single-active-engine on 32-bit Windows), automatic idle unload (`IdleUnloadSeconds`, default 300 s, reclaiming >93% of model memory on Linux), and a shared 1,536 MB LRU graph cache (`models/.optcache/`) so switching between Kokoro FP32, Supertonic, BlueTTS, and Hebrew Piper+Phonikud no longer thrashes caches.
- **Truthful active-engine diagnostics & clean shutdown.** Linux (`status`, `config`, `diagnostics`) and Windows (`Status` tab and `--config`) now report the active engine's actual provider and thread count rather than Supertonic's. Fixed a post-`Main` CUDA/cuDNN vs `libhostpolicy` `SIGABRT` on clean Linux daemon shutdown, suppressed a false home-directory-changed banner when upgrading portable-home AppImages from pre-0.4.0 builds, and guarded tray/MPRIS D-Bus handlers against `NoReplyExpected` buffer-pool corruption.
- **DSP speedups & mixed-rate fidelity.** SIMD-accelerated PCM conversion and Catmull-Rom cubic resampling across mixed 22.05 / 24 / 44.1 kHz multi-engine utterances.
- **Zero regression vs v0.3.2 on Linux:** cold idle RSS +2.08 MB (<= +3 MB ceiling), paired Supertonic 3 RTF +1.32% and Piper RTF -1.72% (both within <= +2%), Linux tarball ~65 MiB (< 75 MiB), `vst-ctl` 7 ms / `vst-speechd` 6–7 ms.

## Windows SAPI 5 convergence

- **All five engines natively inside SAPI 5 (`x64` and `x86`) and OneCore.** Removed static-constructor Supertonic preload so 32-bit readers stay safely below the 32-bit virtual-address ceiling; dynamic sample-rate negotiation preserves each voice's native rate; shared DirectML probing, recovery, CPU fallback, and hang watchdog across all engines, with per-engine GPU eligibility keeping Phonon and Kokoro INT8 on CPU.
- **Control Panel Voice Manager & dynamic SAPI registration.** New Voices tab to browse, download (SHA-256 verified with licence confirmation), sample, and remove voices across all five engines, with automatic SAPI5 + OneCore registration (`40D` HE, `804` ZH, `411` JA, `409` en-US, `809` en-GB) and clean `--unregister`. Windows ZIP stays 100% MIT + Apache-2.0 (zero `espeak-ng`, zero bundled weights).

## Usability & community fixes

- **Optional regex pronunciation rules (`#7`).** Per-rule Regular expression toggle (off by default, backwards-compatible with existing `pronunciations.json` files) across shared `Core` and both the Linux and Windows Pronunciations tabs. Disables Whole Word automatically in regex mode, supports capture-group replacements (`$1`, `$2`) and blank replacements (e.g. skipping parenthetical text) with word-offset alignment preserved, shows parse errors directly in the preview, and enforces a 500 ms per-rule match timeout so slow patterns never stall speech.
- **Linux Mint Cinnamon shortcut setup & Shortcuts tab copy command (`#8`).** Fixed `_vst_kb_conflicts` (and `_vst_kde_conflicts`) exiting non-zero under `set -euo pipefail` when existing non-VibeSuperTonic custom shortcuts, empty `@as []` rows, or modifier-less keys were present, and updated the Shortcuts tab copy box to show the plain `sandbox-setup.sh bind` command (removing the unquoted backtick that hung shells) with a single-quoted `--set` example below.
- **In-app update checker & responsive layout guardrails.** Added GitHub update checking on Linux and Windows, plus automated layout-overflow and Supertonic-absent guardrails across all tabs.

## What has not been tested yet

- **Bare-metal Windows DirectML GPU & interactive desktop pass.** The Windows 10 LTSC VM pass verified `Core.Tests`, `141/141` `Launcher.Tests` (including the permanent STA WinForms `PronunciationsTabRegexTests` exercising the new Regex column, Whole Word lock, capture/blank replacement, and invalid-regex preview error), `x64` + `x86` `polyg2p.dll`, `pack-zip.ps1`, the CI-built `0.4.0` Windows ZIP, `winget validate` on the `1.28.0` `0.4.0` manifests, and live 5-engine x64/x86 SAPI speech — while physical Windows DirectML GPU hardware (`EnableCpuMemArena` + `EnableMemoryPattern = false`) and interactive 100–200% DPI / UAC elevation prompts have not been run on bare-metal Windows hardware yet.
- **Live desktop pass of the `0.4.0` Snap & Flatpak.** GitHub CI passed all 8 `build.yml` jobs (Windows `build`, `linux`, `pack`, `smoke`, `speechd`, `parity`, `snap --test-install`, `flatpak --test-install`) and `flathub.yml` (offline from-source build + linter), while live Kubuntu/Ubuntu desktop hotkeys, Orca, and AutoCopy inside the `0.4.0` sandboxes remain to be spot-checked after release staging.

---

# VibeSuperTonic v0.3.2

*Mixed-language reading, cleaner text, headphone controls and shortcuts you can change
from the app, plus the Windows fixes that 0.3.1 left out.*

```
VibeSuperTonic-0.3.2-linux-x64.tar.gz
VibeSuperTonic-0.3.2-amd64.snap           (built by CI)
VibeSuperTonic-0.3.2-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.3.2-x86_64.AppImage
VibeSuperTonic-0.3.2-win.zip
```

## Reading mixed languages

- **One paragraph, several languages.** Turn on *Detect language* and map each
  writing system (Hebrew, Arabic, Cyrillic, Greek, Korean, Japanese, Chinese,
  Devanagari, Latin) to an installed voice; each run of text is read by its own
  voice. Off by default. A mapped voice that is not installed falls back to the
  normal voice with a notice instead of going silent (`#97`).
- **Pronunciation rules can belong to one language.** A rule with a language set
  fires only on text in that language; rules without one fire everywhere, as
  before. Existing `pronunciations.json` files load unchanged (`#99`).

## Cleaner text before it is spoken

- **Smart text cleanup, on by default.** Links read as "URL link" instead of
  letter by letter, `[label](url)` reads its label, Markdown formatting marks,
  decorative dividers and emojis are dropped, PDF ligatures (ﬁ, ﬂ) are expanded,
  fenced code blocks read as "code block", and long hashes, IDs and deep file
  paths are shortened. Citations like `[1]`, chat timestamps, quoted email and
  splitting `camelCase` names are available but off. Every rule and spoken label
  is in the Tune tab, and the Pronunciations tab's test box shows the result.
  Highlighting and seeking still line up with the original text.

## Sound

- **Pitch.** A pitch slider (−6 to +6 semitones) that keeps the speaking speed,
  in the Tune tab, in `vst-ctl render --pitch`, and from screen readers through
  Speech Dispatcher's pitch setting.
- **Less dead air.** Edge trimming between chunks now also applies to exports and
  to Speech Dispatcher, and an optional setting trims the half second of silence
  the Supertonic voices start with (always on for screen readers) (`#84`).
- **Optional sound cues** for pause, resume, rate change and notices such as
  "nothing selected".
  Off by default (`#42`).

## Controls

- **Headphone and media keys (Linux).** Play/pause, stop, next and previous
  sentence work from headphone buttons and the desktop's media widget while
  something is being read. VibeSuperTonic shows up as a player only while it
  reads, so it never takes the media keys from your music player when idle. The
  widget says "Reading aloud" unless you opt in to showing the text.
- **Shortcuts tab (Linux).** Lists all eight actions and their keys. On Plasma 6
  and GNOME 48 or newer it opens the desktop's own shortcut dialog, so changes
  apply at once without logging out.
- **Re-binding keeps your keys.** Running `bind` again no longer resets
  shortcuts you changed; `--reset-bindings` does that on purpose.
- **Reader tab:** *Paste & read* and *Read clipboard* buttons, and a progress line
  (sentence and time left).

## Diagnostics and export

- **`vst-ctl diagnostics --bundle`** (Linux) and **`VibeSuperTonic.exe --diag`**
  (Windows) write a ZIP for bug reports with versions, settings, logs and status.
  The text you had read aloud is left out.
- **Very long exports split into chapters.** Inputs over about 2 million characters
  are cut at headings, `---` or blank lines into numbered files (`#100`).
  `vst-ctl render` gains `--bitrate`.

## Windows

- **Settings made on Linux no longer reset on Windows.** A `settings.json` without
  a schema version is now read as the version it is, so engine speed, DirectML
  and per-voice settings survive (`#145`).
- **Stopping and errors:** stopping speech cancels the model run cleanly, a failed
  DirectML load falls back to the CPU, and a read-only install folder no longer
  optimises the model twice (`#113`, `#118`, `#141`, `#146`).
- **Installed for all users:** a second, standard account now sees the shared
  install as working, and *Repair* asks for each fix once (`#142`, `#143`).
- **Command line:** conflicting commands and out-of-range `--set` values are
  refused instead of half-applied (`#117`). A broken `settings.json` is reported
  in Status and never overwritten (`#144`).
- **Export tab:** the preview no longer freezes the window and leaves no temporary
  files behind (`#163`).
- **The ZIP** no longer carries `DirectML.Debug.dll`.

## Fixes (Linux)

- The last open items of the 2026-11-30 code review: native model sessions are
  disposed only once a render has finished (`#156`); a corrupt resumed download
  restarts from the beginning (`#164`); render honours the daemon's `--voice`
  (`#159`); removing a voice cancels its calibration (`#160`); the portal copy key,
  tray and Wayland clipboard clean up after themselves (`#132`, `#137`, `#109`);
  Reader tab keyboard movement on wrapped lines and emoji (`#161`); and the
  sandboxed file dialogs in the snap (`#157`).
- `vst-ctl` refuses `render --format aac --out x.aac` and render options on verbs
  that do not take them, and every verb has `--help` (`#136`).

## Settings format

`settings.json` moves to schema 9. New keys are additive and unknown keys are
kept, so an older version reading the file loses nothing.

---

# VibeSuperTonic v0.3.1

*Batch 1 (Linux safety, 0.3.0 regressions, packaging & docs). Windows fixes follow separately in Batch 2.*

```
VibeSuperTonic-0.3.1-linux-x64.tar.gz
VibeSuperTonic-0.3.1-amd64.snap           (built by CI)
VibeSuperTonic-0.3.1-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.3.1-x86_64.AppImage
```

> **Batch 1 scope:** This release ships the Linux fixes (Tracks 1A–1D). Windows SAPI / RenderHost / installer catch-up items (`#113`, `#117`–`#118`, `#141`–`#146`) are **not** in this cut and ship in **Batch 2**.

## Audio, downloads & text pipeline (Track 1A)

- **Audio sink drain & interruption safety:** `LazyAudioSink` tracks in-flight `Write`/`Drain` calls with a refcount and `_drained` gate so interrupting or disposing playback never races ahead of pending writes (`#112`).
- **Reliable voice & model downloads:** `ModelDownloader` verifies SHA-256 into a temporary file before moving into place, validates `Content-Range` on HTTP 206, retries cleanly from byte 0 on HTTP 416, honours cancellation inside verification, and reports aggregated `OverallBytesReceived` / `OverallBytesTotal` progress; `PiperVoiceInstaller.PruneAsync` preserves `.part` files for resumable downloads (`#115`, `#124`).
- **Smarter clause splitting, SSML & speed guards:** `SentenceChunker.CutSecondAtClause` prefers multi-sentence splits and handles CJK soft punctuation and curly quotes/guillemets (`#123`); `Ssml.Strip` / `TryParse` skips a leading `\uFEFF` BOM and handles apostrophes inside XML comments (`#125`); `Sonic`, `TimeStretch`, and `PiperRate` guard against non-finite or non-positive speed values (`#126`).
- **Faster startup & cleaner errors:** `OrtSynthesizer.SampleRate` reads `tts.json` without loading the 380 MB model; `ExportRunner` keeps the rolling last 20 lines of ffmpeg stderr; `EdgeSilence` clamps with `long`; `SpeechSession.Resume` guards against `_disposed`; `Dehyphenator` handles soft hyphens before newlines (`#127`).

## Background service & screen reader (Track 1B)

- **Interrupting playback & provider re-evaluation:** Interrupting verbs stop active playback before probing/retuning the audio device (`#112`), and `ReadSelection` / `RestartAt` / `RenderAsync` re-evaluate the CPU/GPU provider policy when idle (`#114`). Utterance planning and startup are serialized under `_utteranceGate` with pinned `SpeechSessionOptions` (`#129`), and `Seek` inherits the interrupted utterance's voice/language only for in-place seeks rather than brand-new UI utterances (`#154`).
- **Selection, rate & voice lifecycle:** X11 self-capture matches attached `vibesupertonic-ui` PIDs (`#130`) and skips the `CLIPBOARD TIMESTAMP` wait on fresh PRIMARY (`#131`); `StepRate` preserves per-utterance `--voice`/`--lang` and handles `Preparing`/`startPaused` (`#133`); `VoiceInstallAsync` logs calibration to `daemon.log` and `VoiceRemove` unloads active Piper sessions (`#134`).
- **Subscriber events & snapshots:** `UiAttachedChanged` fires after `_subscribers` insertion and on all detach/slow-drop paths (`#128`); `--voice`/`--lang` snapshots, Piper-only startup logging, `engineNote` propagation, and `Seek` notices are fixed (`#135`).
- **Speech Dispatcher responsiveness (`vst-speechd`):** The module polls `stdin` and `stdout` together so `STOP` and `PAUSE` interrupt mid-chunk (`#122`/`#55`), forwards named-voice language to espeak fallback/`CHAR`/`KEY`, and detects `POLLHUP`/`POLLERR` on `stdin` (`#139`).

## Desktop window & UI tests (Track 1C)

- **Reader, Export & Pronunciations tabs:** `ReaderTab` surfaces drop notices, handles `OpenReadAsync` drops, supports keyboard word/char/line navigation, clamps EOF seeks, deduplicates history, and guards `Reslice` boundaries (`#119`, `#120`, `#140`). `ExportTab` uses `ChosenVoice` on Read, disables controls while busy, hides WAV bitrate on initial load, chunks large file loads, and sets `AutomationProperties.SetName` (`#119`, `#45`, `#140`). `PronunciationsTab` uses portal-safe stream I/O (never truncating an opened export target if status refreshes concurrently, `#158`), validates 6-field rules strictly, and restores state in `try/finally` (`#119`).
- **Voices, Tune, Status & MainWindow:** `VoicesTab` preserves status notices and download progress across re-renders/searches (`#121`) and leaves non-NC licence text foreground inherited so all 55 non-NC voices render visibly (`#155`); `TuneTab` and `SettingsFile` fix reset/picker/concurrency/save-guard races, preserve unsaved global toggles across non-All resets (`#158`), and use unique temp files (`#138`); `StatusTab` displays `"auto"` threads and `MainWindow` surfaces toolbar errors (`#140`).
- **Headless UI test suite:** Added `VibeSuperTonic.Ui.Tests` (`Avalonia.Headless.XUnit`, 134 tests) (`#153`).

## Packaging, CI, warnings & docs (Track 1D)

- **Clean builds & pipeline safety:** Resolved all remaining Linux compiler and analyzer warnings (`0 Warning(s), 0 Error(s)` in Release and Debug, `#69`), and eliminated remaining early-exiting pipelines under `set -euo pipefail` in `build/` and `.github/workflows/` (`#74`).
- **Tarball & AppImage hygiene:** `build/pack-tar.sh` writes `.espeak-*` probe files to a trap-cleaned temporary directory outside `$staging` and `build/check-composed-tree.sh` refuses any stray `.espeak-*` (`#116`); `build/appimage-speechd.sh` skips symlink creation on `--check`/`--remove`/`-h`/`--help`, verified by `build/check-appimage-speechd.sh --negative-control` (`#147`).
- **CI, autotune & sabotage coverage:** Fixed `.github/workflows/release.yml` (`workflow_dispatch` version fallback, `tag_name`, trimmed `release-body.md`), documented `--cleanup=verbatim` for annotated tags, gated `snap`/`flatpak` on `parity` in `build.yml`, expanded `flathub.yml` path triggers, guarded `kill "$xvfb_pid"` in `pack-snap.sh`, added OpenVINO and WebGPU support to `vst-autotune.sh`, fixed quoting in `budget-sabotage.sh` (`#148`–`#149`), and added `he_dict`/`ar_dict` sabotage cases to `payload-sabotage.sh` (`#153`).
- **Docs & release notes:** Updated `INSTALL.txt` (including the Linux AT-SPI accessibility note naming `vst-ctl` and `vst-speechd`, plus `SpeechRate.DefaultCeiling = 1.05f`), `README.md`, `RELEASE_NOTES.md` (correcting four factual errors in v0.3.0), `metainfo.xml`, `build/aur/`, and documentation counts (`#39`, `#111`, `#150`–`#152`, `#73`).

---

# VibeSuperTonic v0.3.0

*Most of a 103-item code review, fixed in one release: fewer silences, more keys, and
a Windows engine that does what SAPI asks.*

```
VibeSuperTonic-0.3.0-linux-x64.tar.gz
VibeSuperTonic-0.3.0-amd64.snap           (built by CI)
VibeSuperTonic-0.3.0-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.3.0-x86_64.AppImage
VibeSuperTonic-0.3.0-win.zip              (built by CI)
```

## Short sentences keep their first and last words

- **The Supertonic voices are no longer asked to speak faster than 1.05×**;
  a faster rate is made up by time-stretching afterwards. Above about 1.1 the
  model dropped or garbled the edge words of one- to three-word sentences, on
  all ten voices. Before, the limit was 1.3. Linux and Windows. A "Rate clamp
  ceiling" you set yourself is kept, except that on Windows a value of exactly
  1.3, the old default, becomes 1.05, because Windows saved the default as if
  it had been chosen. The setting can now go as low as 1.05.

## Fewer pauses while reading (Linux)

- **A long second sentence no longer leaves a wait after the first.** When a
  passage opened with a short sentence, the next one could take longer to
  prepare than the first took to say, and you heard up to 3 seconds of
  silence. A long second sentence is now split after a comma, semicolon, colon
  or dash. Measured on 40 paragraphs: 2 to 5 such waits before, 1 after (a
  sentence with no comma to split at).
- **The pause between sentences is the voice's own.** The voice adds about half a
  second of silence before and after each piece it reads, so the joins between
  pieces were 1 to 1.5 seconds against about 0.4 inside a piece. They are now
  trimmed to 0.5 seconds, and 0.3 at a comma split. "Silence between chunks"
  on the Tune tab now defaults to 0 and is added on top when set.
- This applies to reading aloud through the background service (the read
  key and the window). Screen readers, export and Windows are unchanged.

## Screen readers (Speech Dispatcher, Linux)

- **Text in a language with no installed voice is read in the default voice.**
  Before, it was silent.
- **Reading single characters speaks punctuation, spaces and capitals**, and
  key names are said in the voice's language.
- **Stopping speech no longer stops the background service**, and one bad
  request no longer takes the module down for every request after it.
- **Hebrew and Arabic now have their pronunciation data in the package.**

## The background service

- It answers the hotkeys before it has loaded a voice, starts with the voice
  you chose rather than the first one, and keeps running through errors that
  used to end it, including an X server that dies while it reads a selection.
- On Wayland, memory no longer grows with every press.
- A selection program that never answers costs 2 seconds, not 4.
- Starting a Piper voice is about 100 ms faster on the CPU. The price is
  disk: each Piper voice now takes about twice its size, for the cached
  optimised copy.

## New keys

Six new hotkeys, all on Ctrl+Alt, beside the read and stop keys:

| Key | What it does |
| --- | --- |
| Ctrl+Alt+` (Ctrl+Alt+; under a Hebrew layout) | Pause or resume |
| Ctrl+Alt+= and Ctrl+Alt+- | Faster and slower |
| Ctrl+Alt+PgDn and Ctrl+Alt+PgUp | Next and previous sentence |
| Ctrl+Alt+~ | Read the clipboard |

They are set up when the hotkeys are bound, so an existing install gets them by
binding again. The tray has a "Pause or resume reading" row, and keeps showing a
notice or an error after the reading ends. `vst-ctl` gained the same commands:
`pausetoggle`, `rate +1`, `rate -1`, `rate reset`, `seek --sentence +1` and
`read --clipboard`.

- **Pressing the read key to stop a reading no longer presses Ctrl+C** when
  AutoCopy is on.

## Reading text

- Sentences in Chinese, Japanese, and other scripts with their own full stop
  are split where they end. Emoji no longer count as Chinese.
- Curly apostrophes inside words (don’t) are handled like straight ones,
  including in pronunciation rules.
- Text with nothing to say gives a notice instead of a silent start.
- SSML that begins with an XML declaration is read.

## The window

- **The Reader tab:** drop a `.txt` file on it to read it; Enter seeks to the
  sentence or reads a "Recently read" row; notices and errors are shown.
- **The Export tab:** a Read button; a bitrate choice for MP3 and AAC; an
  ffmpeg that fails says why. AAC export uses an MP4 container (`.m4a`), and
  `--out *.aac` is refused with an explanation.
- **Pronunciation rules** can be exported to a file and imported again.
- Edits on the Tune tab survive a refresh, and a failed request to the daemon
  no longer closes the window. Accessible control labels were added for UIA /
  headless tests (Linux still has no AT-SPI accessibility tree in Avalonia 11.3,
  so `vst-ctl` and `vst-speechd` remain the accessible Linux surfaces).
- Voice downloads resume where they stopped.

## Installing (tarball)

- `install.sh --autostart` starts VibeSuperTonic at login with the voice
  already loaded, and `uninstall.sh` removes that again. It is off unless you
  ask for it.

## Windows

- **Speed and volume set by the SAPI program apply as it changes them**, and
  so do volume and pitch inside the text (SAPI's SSML parser drops `<emphasis>`,
  though legacy SAPI XML `<emph>` still applies).
- **Reading punctuation aloud and spelling words out work.** Spelling out no
  longer applies the pronunciation rules first.
- **One word no longer ends in over a second of silence**: the pause after it
  is now 0.4 s, and adjustable.
- **Installing asks whether the voices are for you or for every user** of the
  computer. The default is you, and on a standard account the voices now land
  in your own account, not the administrator's who approved the prompt.
- **A damaged `settings.json` is kept**, never replaced with defaults, and
  `--set` refuses to change it.
- `--repair` checks everything again before reporting, so a fresh install's
  first repair now succeeds, and a missing 32-bit engine is reported instead
  of passing as "not shipped".
- Starting a voice is about 1 second faster after the first time.

## Licences

Unchanged from 0.2.11: the source is MIT, and each package as a whole is
GPL-3.0-or-later because it includes espeak-ng. The snap and the Flatpak also
include an LGPL ffmpeg for export.

---

# VibeSuperTonic v0.2.19

*The read key no longer repeats stale text, and it can stop what it is reading.*

```
VibeSuperTonic-0.2.19-linux-x64.tar.gz
VibeSuperTonic-0.2.19-amd64.snap           (built by CI)
VibeSuperTonic-0.2.19-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.2.19-x86_64.AppImage
VibeSuperTonic-0.2.19-win.zip              (built by CI)
```

## Stopping and starting

- **Pressing the read key on the text already being read stops it.** Before,
  a second press on the same selection did nothing. Linux, both X11 and
  Wayland.

## Programs that do not share what you highlight (Wayland)

Some programs never publish the text you highlight. PdfCraft is the one that
showed it: highlighting there changes nothing the daemon can see, so the read
key read whatever you had highlighted last in another window. The Tune tab has
a new group, "If the hotkey reads the wrong text", with two switches. Both are
off by default, and the daemon needs a restart to apply a change.

- **Read the clipboard when I copy after selecting.** You press Ctrl+C
  yourself, then the hotkey. If the highlight has not changed since the last
  press and the clipboard has, the key reads the clipboard. This switch
  existed before; on Wayland it now also decides by what changed since the
  last press, which is the new part.
- **Press Ctrl+C for me (AutoCopy).** When the highlight has not changed
  since the last press, the daemon presses Ctrl+C through the desktop's
  remote-control portal and reads the clipboard. This is Wayland only. The
  first time, the desktop asks your permission and that press reads nothing;
  approve and press again. The grant is remembered.

What AutoCopy costs, measured on Kubuntu with the AppImage:

- **The copied text replaces your clipboard.** It is not put back, so a
  clipboard holding an image or other formats loses them.
- **Each Ctrl+C it presses lands in the clipboard history** (Klipper showed
  it). That includes the first press after the daemon starts, and the press
  that stops a reading, because both see an unchanged highlight.
- **Not tested inside the snap or the Flatpak.** The portal may be out of
  reach from there, in which case AutoCopy will not work in those packages.
- **X11 has no AutoCopy.**

## AppImage

- With a portable home, binding the hotkeys and logging in again now makes KDE
  run the AppImage. Before, KDE's cached shortcut could still start an earlier
  snap.

## Windows

- Nothing that changes how the voices work (the shared code changes by one
  settings name). The notes in the ZIP now tell you to press "Repair all"
  on the Status tab, and give `VibeSuperTonic.exe --register` for a command
  prompt.

---

# VibeSuperTonic v0.2.18

*Fixes for the snap and the Flatpak, found the day 0.2.17 shipped.*

```
VibeSuperTonic-0.2.18-linux-x64.tar.gz
VibeSuperTonic-0.2.18-amd64.snap           (built by CI)
VibeSuperTonic-0.2.18-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.2.18-x86_64.AppImage
VibeSuperTonic-0.2.18-win.zip              (built by CI; unchanged)
```

0.2.17's store packages had been tested by CI and, for the snap, on a desktop.
The first test of the Flatpak on a desktop found three faults, and a closer
look at the snap found a fourth. None of them affects the tarball or the
AppImage.

## The snap

- **Exporting a new file from a window the tray opened works.** It failed
  with "the folder /run/user/1000/doc/… does not exist". The desktop's file
  dialog gave the file to a part of the snap that cannot see it. The window
  now hands that permission on to the part that can. Replacing an existing
  file had always worked, which is why 0.2.17's own check passed. A window
  opened from the application menu was never affected.

## The Flatpak

- **The window opens on Wayland desktops.** It closed straight away with
  "XOpenDisplay failed". The package asked for X11 only as a fallback, which
  Flatpak withholds whenever Wayland is present, and the window draws only
  through X11. It now asks for both: X11 for the window, Wayland so the hotkey
  can read the selection.
- **The tray icon appears.** It never did: the sandbox may not claim the name
  the icon normally registers under, and the error ended the icon's setup. It
  now registers under the name the sandbox does allow. If you saw a
  VibeSuperTonic tray icon with the 0.2.17 Flatpak, it came from another
  installation.
- **Export, and reading the selection, work inside the sandbox.** Checked on
  Kubuntu: a new file and an overwrite through the file dialog, and KDE grants
  the sandbox the Wayland protocol the hotkey reads the selection with.

---

# VibeSuperTonic v0.2.17

*A snap and a Flatpak, so it can be installed from the Ubuntu App Center and from KDE Discover.*

```
VibeSuperTonic-0.2.17-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.17-amd64.snap           (built by CI)
VibeSuperTonic-0.2.17-x86_64.flatpak       (built by CI)
VibeSuperTonic-0.2.17-x86_64.AppImage
```

## Two new ways to install, and the AppImage moves to third

Linux now offers four packages of the same build, in this order: the **snap**
(what the Ubuntu App Center installs, and what Kubuntu's Discover lists), the
**Flatpak** (Flathub, which Discover lists once Flatpak support is added), the
**AppImage**, and the **tarball**. The tarball is still the one the other three
are built from.

Both new packages are sandboxed. That changed three things, all invisible when
they work:

- **Models and settings live in the sandbox's own directory**,
  `~/snap/vibesupertonic/common` or
  `~/.var/app/io.github.hananel_hazan.VibeSuperTonic/data/vibesupertonic`,
  because the program's directory is read-only there. Both survive updates.
- **An update does not claim the program moved.** snapd renames the program's
  directory and `$HOME` on every refresh. The "re-bind your hotkeys" check now
  compares the paths that stay the same, so snap users do not get a false warning
  after each update.
- **In the Flatpak, the window, the hotkey and the screen reader module all find
  the same daemon**, and a daemon started by a hotkey press keeps running after
  the press ends.

**On Flathub, the Flatpak is built by Flathub, from source.** Flathub does not
take prebuilt archives, so its build compiles this release's tag and espeak-ng
there, offline, from pinned sources, and runs the same packer and the same
checks as the tarball. It carries the .NET runtime that Flathub's SDK provides,
10.0.12, the same as the other packages, and gets .NET fixes when Flathub
updates that SDK. The listing appears once Flathub's
review is done; until then, the `.flatpak` file on this page installs the same
program.

## Export works in the snap and the Flatpak

A sandbox cannot see the system's ffmpeg, so both packages carry a small one of
their own, built only for this: MP3, AAC and FLAC, LGPL, 1.9 MB, with its
source offer in `LICENSE-FFMPEG.txt` beside it. The tarball and the AppImage
still use the system's.

- **Saving through the desktop's file dialog works** from a window the tray
  opened, not only from one opened from the menu. The tray's window used to
  get a file it was not allowed to write, and the export failed with "the
  folder … does not exist".
- **Export while VibeSuperTonic is reading aloud is refused, and says why
  until the reading ends.** The message changes to "You can export now" when
  it does, so you know when to try again. Before, the refusal was a bare
  "busy (Speaking)", and in the snap it came out as an unrelated
  `/proc/1/cmdline` error.

## Hotkeys and the screen reader: one command in a terminal

A sandbox cannot change the desktop's shortcut settings or Speech Dispatcher's
configuration, and asking the stores for that access would need a manual review
for something used once. So both packages carry `sandbox-setup.sh`, which you run
on the host. The Status tab shows the exact command for your install:

```bash
bash /snap/vibesupertonic/current/sandbox-setup.sh bind              # snap
bash /snap/vibesupertonic/current/sandbox-setup.sh speechd-install
```

It uses the same binding and Speech Dispatcher code as the tarball and the
AppImage.

## For everyone on Linux: the screen reader installer is safer

These reach the tarball and the AppImage too, not only the store packages.

- **`speechd-install` undoes itself if it silences anything.** It compares the
  voices Speech Dispatcher offered before the install with the ones it offers
  after. If any is missing, it restores the old configuration, restarts Speech
  Dispatcher, checks again and exits with an error. Before, it printed a warning
  and left the machine as it was, which could mean a screen reader with no voice.
- **It no longer waits forever on a stuck Speech Dispatcher.** It waits on every
  process it asked to stop, and after five seconds it stops them by force.
- **`speechd-install --remove` works when our module is the only thing in the
  configuration.** It used to exit silently at that point.

## Fixed along the way to the store

Nothing below reached a stable channel, but anyone who installed from `edge`
before revision 5 met some of it:

- The daemon could not start inside the snap (the sandbox refused to let it
  listen for the hotkey), there was no tray icon, and there was no sound.
- A click on the tray icon could not open the window, at first because the window
  was started without its libraries, and then again after a logout, because a
  daemon that outlived the session still pointed at the old one. The daemon now
  takes the display from the latest program that talks to it.
- **The window says when the engine is not running.** Stopped from the tray or
  a terminal, the engine went away and the open window still looked as if it
  worked. A bar across the top now says so, on every tab, with a Start it now
  button, and goes away when the engine is back.
- **On X11, the hotkey could stop working after you logged out and back in**,
  with "could not open X display", if the background service had kept running
  from the earlier session. It now uses the display login the key press
  brings, as the tray's window already did.
- **After a restart, the hotkey read nothing in Wayland applications** until the
  window had been opened once. The daemon looked for the desktop's Wayland
  connection inside the snap's private folder, where only the window's launcher
  puts it, and when it was not there settled on X11 for as long as it ran. It now
  makes that connection itself before it chooses. Found on Kubuntu on
  2026-09-27, after a reboot.

- **The Voices tab's Download buttons line up.** Each row put its licence text
  first, and licences run from nothing to a long Creative Commons link, so every
  button sat somewhere else. The button now comes first, the id and details are
  fixed columns with the full text on hover, and a non-commercial licence says
  so in three words, with the link on hover.

- **`bind` no longer adds a second VibeSuperTonic to KDE's menu** in the snap and
  the Flatpak. The entry that carries the hotkeys is now hidden, because the
  package has its own. It looked like a duplicate, and deleting it deleted the
  hotkeys too. `sandbox-setup.sh status` now says so if that has happened.

Checked on Kubuntu (KDE Plasma 6, Wayland), up to revision 10: the hotkey reads
the selection, also after a reboot before any window has opened; the tray opens
the window after a logout and login; **Orca reads through the VibeSuperTonic
voice**; and a held update is applied from the prompt, with the screen-reader
voice running.

## Three things to know about the snap

- **KDE reads new shortcuts only when you log in.** After `sandbox-setup.sh bind`,
  log out and back in once.
- **You choose when an update happens.** snapd holds an update back while any
  of a snap's programs runs, and the background service and the screen-reader
  voice usually are. When one is waiting, VibeSuperTonic now says so in a
  notification with **Update now** and **Later**, and the tray menu keeps an
  "Update now" item until you use it. Update now closes the window, the service
  and the screen-reader voice, and snapd installs the update straight away. The
  next hotkey press takes a few seconds longer while the voice loads, and the
  screen reader uses its default voice until you next log in, or until you run
  `systemctl --user restart speech-dispatcher.service`; the notification and
  the window both say so, and the window's note goes once the screen reader is
  speaking through VibeSuperTonic again. Later changes nothing; snapd installs
  the update by itself within 14 days.

  **Once, to get here:** the revisions already on `edge` do not have this, so
  the update that brings it still needs `vibesupertonic.ctl shutdown`,
  `systemctl --user stop speech-dispatcher.service`, the window closed, and
  `sudo snap refresh vibesupertonic`.

- **A hotkey press in the snap costs about a tenth of a second more** than in the
  other packages: 108 ms per press, measured on Kubuntu, all of it snapd
  setting up the sandbox before our program starts. The tarball, the AppImage
  and the Flatpak do not pay it.

## On stock Ubuntu (GNOME on Wayland)

The hotkey cannot read the selection there. GNOME does not offer the Wayland
protocol that allows it, which is true of every package, not just these. The
screen reader voices and the window work. The store listing says so.

## Licence

As since 0.2.11, the Linux packages bundle espeak-ng and are GPL-3.0-or-later as
a whole. The source stays MIT.

---

# VibeSuperTonic v0.2.16

*Four ways a press could do nothing, and nothing anywhere said so.*

All four reported from daily use between 2026-09-01 and 2026-09-06. Every one is
silent by construction: the product had never recorded a single instance of any
of them.

```
VibeSuperTonic-0.2.16-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.16-x86_64.AppImage      56 MB
```

## The hotkey, if you use a non-Latin keyboard layout

**Read the release note for this one even if nothing else applies to you.**

`Ctrl+`` was dead in any window whose keyboard layout was not Latin. Plasma
matches a **keysym**, and on a `us,il` machine the same physical key emits two
different ones:

```
keycode 49 = grave asciitilde | semicolon asciitilde
             └─ us ─┘           └─ il (Hebrew) ─┘
```

With KDE's per-window layout switching (`SwitchMode=Window`) it followed the
application rather than the clock — dead in the browser the user typed Hebrew in,
alive in a freshly opened Kate. **Stop kept working**, because `asciitilde` is the
shifted keysym in both groups, which is why "I press stop and then read and it
still will not read" read like a wedged daemon and was not one.

Read is now bound to **both keysyms of the same physical key**, tab-separated, so
the same finger movement works in either layout:

```
Read=Ctrl+`\tCtrl+;
```

A different key would have been the easy fix and would have cost everyone their
muscle memory for a fault one keysym wide. The alternate is only written when it
is itself unbound.

**Existing installs must re-run `bind`** — `<AppImage> bind`, or `install.sh` for
a tarball — **and then log out and back in.** kglobalaccel lives inside kwin on
Plasma 6 and cannot be asked to re-read its configuration without risking the
compositor.

## A press the busy application swallowed

Reading a selection is a round trip through the *owning* application's event
loop. Both selection sources allowed **300 ms for the whole transfer**, so a
browser or an Electron app mid-render, mid-GC or mid-extension-host lost the
press. Measured by freezing an owner's event loop, a **0.5 s stall was already
enough**:

```
                 before            after
responsive        21 ms  speaks     25 ms  speaks
stalled 0.5 s    322 ms  lost      528 ms  speaks
stalled 1.5 s    322 ms  lost     1519 ms  speaks
stalled 4.0 s    322 ms  lost     2024 ms  refused, naming a busy application
```

It now waits 2 s for the owner to say anything at all, then 1 s between chunks,
under a 5 s ceiling — so a slow but working application completes and a wedged one
still fails in bounded time. The message said the owner "may have closed", which
was a diagnosis of a different failure.

**And a timeout is no longer mistaken for an end of file.** One `break` covered
both, so a transfer abandoned part way came back as a *complete success* — half a
passage spoken with nothing reporting a fault. A short read is now spoken with a
notice saying so.

X11 had the identical bug; the number now lives in one place.

## A press lost while the daemon was still starting

`vst-ctl` waited a flat 5 s for a daemon it had started. Across 81 launches in one
install's log the median was 0.85 s — but every morning's first start re-execs for
the CUDA provider pack and took **4.07–4.67 s**, with nine landing inside a second
of the budget. When it blew, the press was simply lost; the daemon then finished
starting, so the *next* press worked.

The client now waits **while the process is alive**, under a 30 s ceiling, and
gives up early when it dies. A crashing daemon is reported in 1.5 s with its exit
code instead of after 5 s blaming the clock.

## A voice that installed and then went to the wrong engine

```
17:24:26  voice install: en_US-hfc_female-medium installed
17:24:41  engine: piper -> supertonic
17:24:41  utterance failed: Voice style not found for 'en_US-hfc_female-medium'
```

Five presses in a row. The store cached its list against the timestamp of
`piper/`; an install creates `piper/<id>/`, which moves it, and then downloads the
files *into* that directory, which does not. Anything that asked mid-download
cached the set without the new voice and never looked again — until the daemon
restarted. The tell is in the log: that install line is missing the
"; calibrating" the voice before it has, because the calibration could not see it
either.

The cache key now folds in each voice directory's own timestamp, which also covers
a voice copied in by hand.

## A GPU turned off by a missing file

Same incident, the next line:

```
inference: CUDA failed in use (FileNotFoundException: Voice style not found ...)
inference: CUDA -> CPU (no GPU available — FileNotFoundException: Voice style not found)
```

"No GPU available — Voice style not found" is not a sentence about a GPU. The
mid-render fallback caught bare `Exception`, so any fault latched CUDA off for the
life of the process and the user ran on the CPU with that reported as the reason.

Exceptions that cannot be a provider fault no longer trigger it — deliberately a
deny-list, because the fallback exists to survive faults nobody predicted and
naming what a GPU failure looks like would re-introduce the silence it was added
for. And a net for the rest: **if the CPU retry fails the same way, the GPU was
demonstrably not at fault**, so the latch comes off and the real error travels.

## Speech Dispatcher finally has a speed control

The one thing 0.2.15 listed as known and unfixed. The module forwarded
`SET RATE` only to its espeak fallback and `vst-ctl render` had no way to carry
one, so through Orca the rate slider did nothing to the voice you were listening
to. `render` takes `--rate N`, −100…100, and it **adjusts** what `settings.json`
asks for rather than replacing it. Rate 0 changes nothing and sends no flag, so a
module talking to an older daemon is unaffected.

Both voices read one map — espeak-ng's own 80/175/450 curve — so a fallback
mid-session changes the timbre and not the pace.

**`render` also stopped throwing away half its own plan**: it computed an
utterance plan and streamed the raw model output, so the DSP half of the rate and
your `VolumeTrimDb` reached the hotkey and never reached a screen reader.

## And the silence itself

A refused press left no trace on either side: the message goes to a stderr that a
desktop shortcut discards, and the daemon did not log refusals at all. It does
now, along with both paths that ignore a press and any capture that had to change
what it read.

## Worth knowing

- **Supertonic caps at 0.5x and 2.0x** of your configured speed through a screen
  reader, which is the honest range of its time-stretch. espeak reaches 2.57x, so
  the fast end of Orca's slider is faster on the fallback voice. A Piper voice
  gives the whole request to `length_scale` until the model saturates instead.
- The selection capture can now block for up to 2 s when the owning application is
  busy. That is deliberate: waiting out a busy application beats answering
  instantly with nothing.

---

# VibeSuperTonic v0.2.15

*A speed control that could not be heard, a warning that could not be cleared,
and a word cut in half by the margin.*

Three defects reported from the running install on 2026-09-06, all of them
silent: every one saves correctly, reads back correctly, and is wrong only where
a person is listening or looking.

```
VibeSuperTonic-0.2.15-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.15-x86_64.AppImage      56 MB
```

## Fixed

- **"Piper does not obey the speed change."** The Tune tab wrote *every* field it
  showed into whichever scope was selected, so one deliberate override pinned all
  nine. The reporting install's `PerEngine.piper` was a complete snapshot of the
  tab — `EngineSpeed`, `DspRate`, `VolumeTrimDb`, both chunk sizes,
  `InterChunkSilenceMs` and a `TotalStep`. After that, editing "All voices" saved
  correctly, read back correctly, and changed nothing anybody could hear, because
  every value the global boxes set was shadowed by a copy of itself.

  A scope now keeps only what it does not already inherit — a voice compared
  against its engine, not against the file. Two consequences beyond the fix: an
  override becomes undoable by typing the inherited value back, and an existing
  file cleans itself on the next save in that scope.

  The daemon's Piper rate arithmetic was never at fault. It plans a
  `length_scale` off each voice's measured curve and always did.

- **A greyed-out box is no longer treated as an answer.** The tab disables
  Language and Model steps for a Piper voice — it has neither — and then saved
  them anyway. That is how a Piper scope acquired a `TotalStep`, and it is the
  first half of the warning below.

- **"The recorded measurements no longer describe this machine", and the
  Re-measure button could not clear it.** Three sweeps in the user's log ended
  `no configuration could be measured: FileNotFoundException: Voice style not
  found for 'en_US-hfc_male-medium'`.

  The benchmark is a Supertonic measurement — every profile is stamped
  `Engine: "supertonic"` and there is no Piper sweep — but it took its voice and
  its step count from whatever voice was *in force*. With a Piper voice selected
  it asked for a Supertonic style named after a Piper voice, so every row failed;
  meanwhile the staleness guard compared the stored profile's `TotalStep` against
  a Piper scope's, which is a number no Piper voice has ever run at. A warning
  with an unusable remedy.

  The sweep, what it records, what the guard re-tests and what the startup
  decision is made from all now name a Supertonic voice. A Piper scope can no
  longer shadow `TotalStep` or `Language` at all — filtered on the read, so this
  takes effect on files that already carry the key, with nothing to re-save.

- **The half 0.2.13 left behind.** That release changed what the sweep *records*
  to the effective voice's step count and left what it *runs* reading the file's
  top level, so on any install with a scoped `TotalStep` the rows measured one
  configuration and the profile was stamped with another. Both halves come from
  one place now.

- **A word broken across a line is read as one word again.** Copying
  "Alternative Ground-Truth Configu-\nrations" out of a paper was read as
  "configyoo" and then "rations". Nothing in the pipeline joined them: the
  chunker collapses the newline to a space, so the phonemiser was handed
  `Configu-` and `rations` and said exactly that.

  Every justified PDF, every two-column paper and every hard-wrapped mail
  hyphenates at the margin, and reading those aloud is what this product is for.
  The join is deliberately the conservative half — a lowercase letter after the
  break is the tail of a split word, a capital is far more often a compound that
  wrapped (`Ground-\nTruth`) or a new sentence, and a hyphen inside a line is a
  real hyphen. Paragraph breaks are never joined.

  U+00AD, the invisible soft hyphen, is dropped too. The sanitizer's ranges stop
  at U+009F and never reached it, so a character nobody can see was turning one
  spoken word into two with no line break to explain it.

  It runs before the pronunciation rules, so a rule for a word still matches one
  the margin had cut in half.

## Known, and not fixed here

- **Speech Dispatcher has no speed control.** The module never forwards
  `SET RATE` for a neural voice — only the espeak fallback gets it — and the
  `render` verb computes an utterance plan and then drops its stretch factor and
  volume scale. Through Orca, the rate slider does nothing and `VolumeTrimDb`
  never applies. Reported alongside the above and left for its own change.

---

# VibeSuperTonic v0.2.14

*A word eaten in the middle of a sentence, once every 16 KB of selected text.*

Reported from daily use as "SuperTonic is eating some words in the middle of the
sentence". Found by measurement rather than by reading: the selection path was
the last component still untested after synthesis, chunking, playback and the
GPU had each been ruled out with numbers.

```
VibeSuperTonic-0.2.14-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.14-x86_64.AppImage      56 MB
```

## Fixed

- **A Wayland selection longer than 16 KB could come back with a mangled word.**
  The compositor hands the selection over a pipe, and `read(2)` returns whatever
  bytes have arrived — it has no idea where characters begin. Each block was
  decoded on its own, so a multi-byte character straddling a block boundary had
  both halves turned into U+FFFD. The model has no id for those, so they render
  as nothing: the word around them is heard as eaten, and no screen anywhere
  reports a fault.

  Measured on a 35,000-character selection: the words at byte 16384 and 32768
  came back as `w2048<?><?>`. One decoder now carries the partial sequence
  across reads, which is the whole fix.

  **This is ordinary prose, not an exotic alphabet.** Curly quotes, en and em
  dashes, ellipses and accented letters are all multi-byte, so anything pasted
  from a browser or a word processor is exposed. Whether it bites depends on
  where the boundary falls, which is why it survived from 0.2.10 — it passes for
  every ASCII selection and for most others, and the deterministic way to see it
  is to place a continuation byte at exactly 16384.

  X11 sessions were never affected: that path receives the whole property as one
  array and decodes it once. Speech Dispatcher and `vst-ctl speak` were never
  affected either — neither reads the selection.

## Checks

Four tests, in `Utf8PipeDecoderTests`. The mechanism was extracted from the
P/Invoke so that a test can chop a string at *every* offset rather than at a
lucky one — the defect's whole character is that most offsets are fine.
Reverting the decode to its per-block form fails two of the four, which is the
rule this project keeps: a check that has never been observed failing is not
evidence.

1,431 tests pass.

## Everything else

Unchanged from 0.2.13, including the licence position: the Linux archive as a
whole is GPL-3.0-or-later because it carries espeak-ng, this repository's source
stays MIT, and nothing up to 0.2.10 is affected.

## Windows

Unchanged, as every release since 0.2.9 has been.

---

# VibeSuperTonic v0.2.13

*Two numbers on screen that did not describe what the daemon was doing.*

Both were reported from a running install rather than found by a test, and both
had been true since scoped settings arrived in 0.2.11.

```
VibeSuperTonic-0.2.13-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.13-x86_64.AppImage      56 MB
```

## Fixed

- **The benchmark measured a step count nothing was running.** If you set
  `TotalStep` for one engine or one voice — the Tune tab's scope selector — the
  file's top-level value stops being what your voice uses. Synthesis knew that.
  Four things that only wanted the *number* did not: the Status tab, the
  benchmark's record of the machine it measured, the staleness guard, and the
  decision made at startup.

  The visible symptom was a warning that could not be satisfied: *"the benchmark
  was measured at TotalStep 6, this daemon runs 12"*, on an install where every
  utterance ran at 6. The guard was comparing the global against the global, so
  the one mismatch that existed was the one it could not see. It never reached
  the audio — only the screens that claim to describe the audio.

- **The re-measure button could not clear its own warning.** Pressing "Measure
  this machine" ran the sweep, stored the profile and applied it — and the banner
  stayed exactly as it was, because it is drawn once per window and nothing
  redrew it. A warning that survives the fix it asked for teaches you that the
  fix does not work. It now re-asks after a sweep it requested; a banner you
  dismissed still stays dismissed across a daemon restart, which is what that
  latch was there for.

## Everything else

Unchanged from 0.2.12, including the licence position: the Linux archive as a
whole is GPL-3.0-or-later because it carries espeak-ng, this repository's source
stays MIT, and nothing up to 0.2.10 is affected.

## Windows

Unchanged, as every release since 0.2.9 has been.

---

# VibeSuperTonic v0.2.12

*Four things you can see, and a great deal you cannot.*

The visible half is small and all in the window: the Tune tab's dropdowns were
showing the debugger's view of their own contents, and the Pronunciations tab
threw away unsaved rules when you switched tabs. The invisible half is the
reason this release exists — the project's checks now cover what it ships, and
every one of them has been watched failing.

```
VibeSuperTonic-0.2.12-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.12-x86_64.AppImage      56 MB
```

Same licence position as 0.2.11: the Linux archive as a whole is
GPL-3.0-or-later because it carries espeak-ng, this repository's source stays
MIT, and nothing up to 0.2.10 is affected.

## Fixed

- **The Tune tab's dropdowns were unreadable.** Every picker on that tab — the
  scope, the engine, the language, the voice, the speaker — displayed
  `PickerRow { Value = All, Label = All voices }` instead of the label it was
  holding. A toolkit renders a list item through `ToString()` unless it is given
  a template, and the type had never been asked what it should look like.
- **The Pronunciations tab discarded unsaved rules on a tab switch.** These tabs
  re-read on every visit, and selecting a different tab and coming back is a
  visit — so writing three rules and glancing at the Voices tab lost all three,
  with no warning and nothing to connect it to. It now keeps them and says on
  screen that what you are looking at is unsaved.
- **The scope selector showed a settings key.** "Only piper:en_GB-cori-high" is
  what the file needs to write; it now says "Only cori-high", which is what the
  voice is called two rows above it.
- **`INSTALL.txt` promised something false** — that `vst-ctl` can do "anything
  the window can do". It cannot choose a voice, and now says what each program
  is actually for.

## Under the floor

None of this changes what the product does. All of it changes what happens when
somebody breaks it.

- **The archive has a size budget**, and so does the phonemiser payload, and so
  does `vst-ctl`'s startup time — the last of which replaces a proxy, since
  "the binary is native" is not the same claim as "the binary is fast".
- **The 227 MB the optional GPU pack downloads is now hash-pinned**, to the
  SHA-512 nuget.org itself publishes. It is `dlopen`ed into the speech daemon,
  and it was the one download in the product that did not follow the product's
  own rule.
- **The daemon's socket is checked to be private to you** — 0600 in a 0700
  directory, in both places the path can land.
- **Phoneme parity with piper runs on every push**, negative control first: five
  deliberate sabotages must all be caught before the 327-sentence result is
  believed.
- **A real speech-dispatcher is installed in CI** and asked whether espeak-ng
  still answers after our installer has run, and after it has been removed.
- **The daemon's memory was measured**: it plateaus. Supertonic peaks at 842 MB
  by about the sixtieth utterance and does not move; Piper at 1087 MB by the two
  hundredth. Neither leaks, and the harness that says so was checked against a
  daemon deliberately made to leak.

**A flaky packer bug was found on the way** and is worth naming, because it
could have shipped a broken archive silently: a shell pipeline that ended in
`head -c 4` killed the packer with no message at all, at random, depending on
how fast the machine was that day.

## Windows

Unchanged, as 0.2.9 through 0.2.11 were. Everything here is Linux; the Windows
ZIP ships from the same version number and the same source.

---

# VibeSuperTonic v0.2.11

*Linux gets a second engine, a screen-reader voice, and — because of the first
two — a different licence for the archive.*

Piper joins Supertonic: 65 hash-pinned voices across 35 languages, downloaded on
request from a Voices tab, phonemised by an espeak-ng built into the archive. And
VibeSuperTonic now appears in Orca's list of synthesizers, because the archive
carries a Speech Dispatcher module.

```
VibeSuperTonic-0.2.11-linux-x64.tar.gz     61 MB
VibeSuperTonic-0.2.11-x86_64.AppImage      56 MB
```

**Read the licence note below before upgrading if you redistribute this.** The
archive as a whole is GPL-3.0-or-later from this release onward. Nothing up to
and including 0.2.10 is affected.

## New

- **Piper, as a second engine.** One voice per download, each trained for one
  language, chosen in the Voices tab and used from the Tune tab. The catalog is
  pinned to `rhasspy/piper-voices@v1.0.0` with a SHA-256 for every file, and the
  licence a voice carries is on its row before you download it. Multi-speaker
  voices — LibriTTS has 904 — pick a speaker per voice.
- **A phonemiser in the archive.** espeak-ng, built for this project and pruned
  to the 31 dictionaries the catalog needs, so a Piper voice works on a machine
  that has never installed one. The packer refuses to ship a payload whose
  revision does not match the script that builds it, and checks that every voice
  the catalog names actually phonemises — a missing dictionary otherwise reaches
  you as a voice that installs, selects, and then says nothing.
- **A Speech Dispatcher module, so screen readers can use these voices.**
  `speechd-install.sh` beside `install.sh` registers it; Orca and anything else
  that speaks through speechd then lists VibeSuperTonic. It refuses to register
  an install with no voices downloaded — a synthesizer that appears in the list
  and cannot speak is worse than one that is absent — and it backs up and
  restores the speech-dispatcher configuration it touches. On the AppImage the
  same thing is `./VibeSuperTonic.AppImage speechd-install`.
- **Settings that belong to all voices, to an engine, or to one voice.** A scope
  selector above the Tune tab's fields: rate, volume, chunking and the rest can
  be set once for everything, for every Piper voice, or for the one voice you are
  listening to. The note under the selector says whether what you are looking at
  is that scope's own value or inherited.
- **A tray click raises a window that is already open** instead of reporting that
  one exists — which is what you are clicking to find out.

## Fixed

- **The daemon could not start on a fresh install.** A routing decision read the
  sample rate, which loads a model, from the startup path — on a machine whose
  models had not downloaded yet, that was an unhandled exception before anything
  worked. Found by a new CI job that extracts the tarball into a bare
  `ubuntu:22.04` with no .NET, no display, no audio and no models.
- **A GPU that reported itself healthy and then failed.** The CUDA provider can
  load and still be unusable; the daemon now falls back to CPU with a sentence
  saying so, rather than failing every utterance.
- **A moved install now says so at startup.** Copying the folder elsewhere left
  paths pointing at where it used to be.
- **Three settings that would not stick.** A Piper speaker that snapped back to 0
  after Use, a rate that reverted when Save landed on the same repaint as a
  refresh, and — reported against this release — a volume trim that reverted to
  the file's global value whenever a scope was selected, and then overwrote the
  saved one on the next press. All three were the same defect: a second place
  that filled the same boxes. The Tune tab no longer decides where a value comes
  from.
- **A saved setting that changes nothing audible now explains itself.** Setting a
  value for "all voices" cannot reach a voice whose own scope overrides it; the
  tab names those keys instead of leaving you to wonder.

## Licence — read this if you redistribute

**The archive as a whole is GPL-3.0-or-later from this release onward**, because
it distributes espeak-ng. `LICENSE-PHONEMIZER.txt` in the archive carries the
terms and the written offer for its source, and the exact source tarball is
reproducible from `build/build-espeak.sh`.

This repository's own source stays MIT — no `.cs` file changed licence, and MIT
is GPL-compatible. **Releases up to and including 0.2.10 contain no espeak-ng and
are entirely unaffected**; this is not retroactive.

## Upgrading

Stop the daemon before replacing the binaries — `install.sh` does it for you, and
`INSTALL.txt` says to do it by hand before a manual untar. Linux lets you replace
a running executable, and the result is a new binary on disk with the old one
still answering every hotkey press.

## Windows

Unchanged by this release, as 0.2.9 and 0.2.10 were. Everything here is the Linux
product; the Windows ZIP ships from the same version number and the same source.

---

# VibeSuperTonic v0.2.10

*A portable AppImage install could not bind its hotkeys, and the sentence we
printed about it could lose your models. Both are fixed.*

An AppImage next to a directory named `<name>.AppImage.home` runs with `$HOME`
pointed inside it. That is the standard portable arrangement — AppMan marks every
app it installs this way — and until now VibeSuperTonic refused to bind hotkeys
when it saw one.

```
VibeSuperTonic-0.2.10-x86_64.AppImage      48 MB
VibeSuperTonic-0.2.10-linux-x64.tar.gz     52 MB
```

## Fixed

- **Hotkeys bind under a portable home.** The desktop reads its shortcut
  configuration from one fixed place and nowhere else, so under a redirected
  `$HOME` everything `bind` wrote — `kglobalshortcutsrc` and the launcher
  `.desktop` — landed where the desktop would never look: two shortcuts written,
  no key doing anything. `bind` now recovers the real home from the passwd
  database, which an AppImage cannot redirect, and writes those two files there
  while the rest of the install stays self-contained. Cinnamon needed no
  equivalent — `gsettings` already writes through the session's own service.
- **The old advice could cost you your models, and it is gone.** Refusing to bind
  told you to rename or remove the portable home. If your store lived inside it —
  which is exactly where the portable arrangement puts it — following that
  advice orphaned several hundred MB of models, and the next run started an empty
  store and showed you the first-run screen. The daemon's log and the Status tab
  now describe a portable home instead of warning about it.

## Changed

- **`--help` on the AppImage says where your files are and how to upgrade.** A
  single file has no `INSTALL.txt` to put this in, so it names all three places a
  store can resolve to — beside the image, inside a portable home, under
  `~/.local/share` — points at `store` for which one won, and states the rule the
  tarball has always stated: stop the daemon *before* replacing the file, or the
  old one keeps serving every hotkey press while `status` truthfully reports the
  old version.

## Windows

Unchanged by this release, as 0.2.9 was. Both fixes are in Linux packaging and
the Linux hotkey path; the Windows ZIP continues to ship from the same version
number.

---

# VibeSuperTonic v0.2.9

*Linux gets a second front door: one file you download, make executable, and run.*

The tarball is unchanged and is still the canonical Linux artifact — `install.sh`,
the optional GPU pack and all six packer assertions are verified against it, and a
headless or server install has no use for a single-file GUI bundle. The AppImage
is for everyone else.

```
VibeSuperTonic-0.2.9-x86_64.AppImage      48 MB
VibeSuperTonic-0.2.9-linux-x64.tar.gz     52 MB
```

## The AppImage

- **One file, no .NET, no unpacking.** `chmod +x` and run it. The window opens;
  `./VibeSuperTonic-0.2.9-x86_64.AppImage bind` sets up the two hotkeys.
- **Models and data live beside the file**, in a `VibeSuperTonic/` folder. Keep
  the two together — moving the AppImage on its own leaves the store behind, and
  the next run starts a new one. If the directory is not writable (`/opt`, a
  read-only medium), everything moves to `~/.local/share/vibesupertonic` instead
  and the Status tab says so.
- **The hotkeys do not go through the AppImage.** `bind` installs `vst-ctl` into
  `~/.local/bin` and points the keys there, because reaching it through the image
  costs a filesystem mount on every press — 20.0 ms against 5.3 measured, which
  is inside budget and still not worth paying forever for a 4 MB copy. Both the
  daemon and the window re-check that copy at startup and replace it when it is
  out of date, so upgrading is still replacing one file.
- **Runs on Ubuntu 22.04+, Debian 12+, RHEL 9+, Fedora 35+** — glibc 2.34 and
  above. Measured rather than assumed, and the packer now refuses to build an
  archive whose floor has risen.
- **The optional GPU pack works from the AppImage**:
  `./VibeSuperTonic-0.2.9-x86_64.AppImage gpu-install`. It installs beside your
  models rather than beside the program, which an AppImage cannot write to, and
  `--remove` now takes the whole 3.1 GB away in one directory.
- **Needs FUSE**, like every AppImage. Without it the image cannot be mounted and
  nothing inside it runs; `vst-ctl` and `bind` both say so now, and name
  `--appimage-extract-and-run` as the way through.

## Fixed

- **The engine kept its benchmark and its GPU after the first sentence.** A
  daemon would start on CUDA, say so, and quietly drop to an unbenchmarked CPU
  setting the moment anything was read — because the profile was being looked up
  by directory rather than by file, which reads back as "this machine has never
  been benchmarked". Anyone whose Status tab said CUDA while their reading
  sounded like CPU was seeing this.

## Also on Linux since 0.2.7.5

These shipped in 0.2.7.6 and 0.2.8 and had no notes of their own.

- **An NVIDIA GPU can do the inference.** Measured on an RTX A2000: the wait
  before the first word goes from **802 ms to 77 ms**. It is not in the download —
  `./install-gpu.sh` fetches about 3.1 GB on request — and **on battery the engine
  stays on the CPU** unless you set `GpuOnBattery`, because a discrete GPU is the
  difference between a laptop that lasts an afternoon and one that does not.
- **The engine measures this machine and uses what it measured.** `vst-ctl
  benchmark`, or the button on the Tune tab, tries every thread count worth
  trying and keeps the whole table. It applies to the next thing you ask it to
  read, with no restart — as does unplugging the power lead.
- **A press is no longer silenced by the stop before it.** Reported twice from
  daily use: the text appeared, the highlight never moved, nothing was spoken,
  and the next press worked.
- **KDE and Wayland are supported properly.** Hotkeys are bound the way Plasma
  binds them, and the selection is read from the compositor rather than from X11 —
  on a Wayland session the old path could see almost nothing.

## Windows

Unchanged by this release. The AppImage is a Linux artifact; the Windows ZIP
continues to ship from the same version number.

---

# VibeSuperTonic v0.2.7.5

*The harness found a bug on its first run. This is that bug.*

0.2.7.4 shipped the verification harness. Step 8 failed immediately on the
Windows VM — two of its five whitespace layouts reported word-boundary offsets
that drifted one character per separator:

```
FAIL double space     events=10  off-word=7  max drift=2 chars
    pos=21 len=6 -> " Secon"   <-- not a word start
    pos=43 len=5 -> "  Thi"    <-- not a word start
FAIL paragraph break  events=10  off-word=7  max drift=2 chars
```

Single space, newline and tab passed. That pattern is the diagnosis: `\n` and
`\t` each collapse to one space, so nothing shifts, while `"  "` and `"\n\n"`
lose a character each.

---

## Fixed

- **Word-boundary offsets no longer drift when sentences are separated by more
  than one whitespace character.** The R-14 fix in 0.2.7 corrected each chunk's
  *start* position but not the whitespace the chunker collapses *inside* a chunk.
  Callers then added an index-within-chunk to that start, which is correct only
  while every separator happens to be exactly one character long.

  `SentenceChunker` now returns a per-character map from chunk text back to its
  input, and the engine composes it with the pronunciation/sanitizer map so a
  chunk index resolves to a source position in one lookup. There are two rewrites
  between what the model speaks and what the client holds, and both are now
  undone rather than one.

  Affects any client that highlights while reading, on text with double spaces
  after full stops or blank lines between paragraphs — which is to say, most
  pasted prose.

## Verified

Step 8 now passes all five layouts, plus a deliberately ragged sixth. Step 9 —
offsets under a length-changing pronunciation rule — passed in 0.2.7.4 already
and still does, including the check that a boundary on `kilograms` reports a
length of **2**, the `kg` the user typed.

Core.Tests is 187, up from 179. Eight of the new ones cover this directly,
including the harness's failing input reduced to a unit test and a test that
composes the chunk map with a pronunciation map in the same order the engine
does.

## Worth saying

This bug was live in 0.2.7, 0.2.7.1, 0.2.7.2, 0.2.7.3 and 0.2.7.4 — every
release that claimed R-14 was fixed. Nothing on the Linux side could see it: the
Core tests passed because they tested the chunk map in isolation, and the
end-to-end render sounds identical either way. It took a real SAPI client
reporting real offsets, which is exactly what the harness was built for and why
it ships in `tools\`.

---

# VibeSuperTonic v0.2.7.4

*Ships the harness that proves the last two releases were right.*

0.2.7 fixed two bugs about **where a word-boundary event says the spoken word
is** — a highlight that drifts away from the voice. Working audio does not
demonstrate either fix. Neither does a green build. The only evidence that
counts is a client reporting offsets that land on the right characters, and
until now there was no way to check that without watching a screen reader and
squinting.

Nothing in the engine changes behaviour in this release.

---

## Added

- **`tools\VibeSuperTonic.TestHarness.exe`** — the System.Speech verification
  suite, in the ZIP for the first time. It existed in the source tree and was
  never packaged, so anyone without a build environment could not run the one
  thing that tests the engine end to end through a real SAPI client.

      tools\VibeSuperTonic.TestHarness.exe

  Exit code 0 means everything passed. Run it after the voices are registered and
  the models have downloaded. You will hear it speak — the word-boundary checks
  need real audio timing to fire, so the output cannot be sent to a null device.

- **Step 8 — word-boundary offsets land on real words.** Speaks the same three
  sentences separated five different ways (single space, newline, double space,
  paragraph break, tab) and checks every reported offset against the actual word
  starts of the source text. The separator is the point: the chunker normalises
  whitespace, and that is what made chunk positions unrecoverable by search
  (R-14).

- **Step 9 — the same with a length-changing pronunciation rule.** Installs a
  `kg` → `kilograms` rule, speaks two sentences using it, and checks that
  nothing drifts by the seven characters the substitution adds — and that a
  boundary landing on `kilograms` reports a length of **2**, the source token the
  user actually typed, not 9 (R-2). Your `pronunciations.json` is backed up and
  restored, including if the step fails.

  These two are not circular, though they look it. System.Speech builds
  `SpeakProgress.Text` *by substringing your prompt at the offset the engine
  reported*, so comparing those two always agrees and proves nothing. The ground
  truth here is computed independently from the source string.

## Under the hood

- **`VibeSuperTonic.Core` grew to fourteen files** — the DSP (`Sonic`,
  `TimeStretch`), the language table, log rotation, the model manifest and
  downloader, and the telemetry DTO all moved in. Three duplicated types are gone
  with them, including a twenty-property telemetry DTO that existed once in the
  engine and once in the launcher with a "keep in sync" comment on each.
- **`RenderSanity`** — decides whether a buffer is speech without ears: pauses at
  phrase boundaries, and amplitude modulation in the 2–8 Hz syllable band. Phase 0
  of the Linux port raised the objection that a fast render of garbage passes RTF,
  peak, RMS and duration; this is the answer. 179 tests now, up from 90.
- The harness ships **framework-dependent**, like RenderHost and for the same
  reason: SAPI loads the engine into it, so ONNX Runtime ends up hosted there, and
  a self-contained single-file host crashes it. A verification tool shaped
  differently from a real SAPI client would not be verifying much.

## Upgrading

Drop the ZIP over your install. If you only want to run the checks, `tools\` is
self-contained apart from the .NET 10 x64 runtime you already need.

---

# VibeSuperTonic v0.2.7.3

*Voices listed, voices silent. The missing piece was never .NET.*

A field report against 0.2.7.2: 32-bit readers now listed all ten voices, the
user selected one, and nothing was ever heard — while the Control Panel spoke
normally. `engine.log` had the answer and phrased it as badly as Windows knows
how:

```
Unable to load DLL 'C:\...\engine\x86\onnxruntime.dll' or one of its
dependencies: The specified module could not be found. (0x8007007E)
```

That file was present. `0x8007007E` is `ERROR_MOD_NOT_FOUND` and the load that
failed was a **dependency** — the **Visual C++ runtime**, which ONNX Runtime's
native library links against and which the message never names. The x64
redistributable was installed (something else had brought it along); the x86 one
was not. So the 64-bit Control Panel worked and every 32-bit reader was mute.

---

## Added

- **The Status tab now checks the Visual C++ runtime**, x64 and x86, alongside
  the .NET rows — and can install either for you, same as the .NET ones: confirm,
  UAC, winget, verified by re-probing rather than by exit code.
- **The "32-bit SAPI clients" row distinguishes listed from working.** With
  registration complete but the C++ runtime missing it now reads *"voices are
  listed but produce NO audio — Visual C++ runtime (x86) is missing"*. Reporting
  "all 10 voices visible" there was true and useless.
- **The startup warning covers both prerequisites** and names which one is
  missing, because they fail in opposite ways:

  | Missing | Symptom |
  | --- | --- |
  | .NET 10 runtime (x86) | reader lists **no** voices |
  | Visual C++ runtime (x86) | voices **are** listed, and silent |

## Fixed

- **The engine no longer passes `0x8007007E` along unedited.** A native load
  failure is caught at the ONNX Runtime load site and rethrown naming the likely
  cause, the host's bitness, and the exact winget command. That text reaches you
  in two places you would actually be looking: `engine.log`, and the Monitor
  tab's **Last error** column.

  The old message was worse than unhelpful — it named `onnxruntime.dll`, which is
  present, so everyone who read it went and checked that file, found it, and
  started hunting a corrupt download.

## Documentation

- README and `INSTALL.txt` now list **both** runtimes, in both architectures,
  with a table of what each failure looks like. Previously they named only .NET —
  correct as far as it went, and it did not go far enough.
- Both now end with the step that is easy to miss: after installing anything,
  press **Repair all** *and restart your reader*. A reader that was already
  running keeps the old, failed engine loaded until it restarts.

## Why this keeps happening

The engine is a COM in-process server, so it runs inside somebody else's process
and inherits that process's bitness and its runtime search. Every dependency it
has must therefore exist twice, and the 32-bit half of the pair is the one no
modern machine has by default. The engine cannot ship its own copies either —
`dotnet publish --self-contained` with `EnableComHosting` fails outright with
`NETSDK1128`.

What is left is detection. Three releases in, the Status tab now checks all four
prerequisites, states which is missing, describes the symptom it produces, and
offers to install it.

---

# VibeSuperTonic v0.2.7.2

*Fixes a warning that told you the opposite of the truth, and lets the app
install the prerequisite itself.*

0.2.7.1 added a startup warning for the case where 32-bit readers cannot see the
voices. It fired too widely and then described the wrong cause — including,
absurdly, telling a user who had just installed the 32-bit runtime that it was
not installed, while the Status tab two inches away reported it present.

---

## Fixed

- **The 32-bit warning no longer fires on a freshly extracted folder.** It was
  triggered by "32-bit clients cannot see the voices", which is the ordinary
  state of an install that has not been registered yet — so a normal first run
  produced an alarming modal about a problem that pressing **Repair all** was
  about to solve. It now fires only for the missing x86 runtime: the one cause
  you cannot discover for yourself and cannot fix from inside the app's normal
  flow.
- **…and no longer states a cause it has not checked.** The text hardcoded "the
  32-bit .NET 10 runtime is not installed" regardless of why 32-bit was not
  working. A diagnostic that contradicts the evidence on screen is worse than no
  diagnostic at all. It now reports what was actually detected, naming the
  versions it found.

## Added

- **The Control Panel can install the .NET runtime for you.** If one is missing,
  the launch warning offers to install it, and either runtime row on the Status
  tab can be double-clicked to do the same. It runs `winget`, so the package is
  verified against Microsoft's own manifest — the app never downloads an
  executable itself and runs it elevated.
  - **Never silent.** A machine-wide runtime install is always confirmed first,
    with the exact command shown, and always raises UAC. "Repair all" skips it
    unless you confirm, because registry writes and model downloads are what that
    button promises and installing a system runtime is not. `--repair` on the
    command line skips it too and prints the command instead.
  - Success is judged by re-probing for the framework, not by winget's exit code:
    winget returns non-zero for benign outcomes like "already installed", and a
    zero exit does not prove the runtime landed where the engine will look.
  - If winget is absent, it says so and points at the download page rather than
    failing obscurely.

## Documentation

- **The README now leads with the prerequisite** instead of mentioning it in a
  parenthetical. It explains why 32-bit matters even on 64-bit Windows, gives
  both winget commands, and states plainly that skipping the x86 runtime means
  32-bit readers show *no* entries at all while the Control Panel's own Test
  button keeps working — the combination that reads as "the app is fine, my
  reader is broken".
- Corrected throughout: the engine needs the plain **.NET Runtime**, not the
  **Desktop Runtime**. It targets `net10.0-windows` but uses neither WinForms nor
  WPF, so its runtimeconfig asks only for `Microsoft.NETCore.App`.
- The README now answers "why not just bundle the runtime?" with the actual
  build error — `NETSDK1128: COM hosting does not support self-contained
  deployments` — rather than leaving it as an obvious-looking omission.

## A note on fresh installs

A newly extracted folder legitimately shows several red rows: no voice tokens, no
CLSID, no models. That is the pre-registration state, not damage. Press **Repair
all** — it registers the voices (one UAC prompt) and downloads the models. The
README now says so at the step where you will see it.

---

# VibeSuperTonic v0.2.7.1

*Hotfix. The voices were fine; the Control Panel was lying about them.*

If you installed 0.2.7, opened Balabolka or Lingoes, and found no VibeSuperTonic
voices at all — while the Control Panel's own Test button spoke perfectly — this
is the release that explains why, in words, the moment you open it.

Nothing about speech changed. This is entirely about the product telling the
truth when something is missing.

---

## The problem

The engine is a COM in-process server: it loads *inside* your reader, so it needs
the .NET 10 runtime **in the same bitness as that reader**. Most SAPI clients are
still 32-bit — Balabolka, Lingoes, many NVDA setups — and the 32-bit runtime is a
separate download that almost nobody has.

Without it, the launcher registered nothing for 32-bit. Not a partial install —
*nothing*, so those programs showed no VibeSuperTonic entries whatsoever. Then:

- The Status tab reported **"all 10 voices registered"**, because it only
  inspected the 32-bit registry view when it had already decided to populate it.
- The x86 CLSID row rendered **"(skipped — no x86 engine or runtime)"** as a
  green pass.
- The one amber row that did mention it was truncated mid-sentence by the column
  width.
- And the Control Panel's own voices worked, because it is 64-bit and
  self-contained.

Eleven green ticks and working audio, on a machine where no reader could find a
single voice. The natural conclusion is that the readers are broken, which is the
most expensive possible way for this to fail.

## Fixed

- **The Status tab now says it plainly.** A new **32-bit SAPI clients** row states
  the outcome rather than the steps: either "all 10 voices visible to 32-bit
  hosts", or "NO voices — the 32-bit .NET 10 runtime is not installed". The voice
  token row now names which bitnesses it actually found.
- **The fix instructions are visible.** Every check has always carried a
  `FixHint` — the exact winget command — and the Status grid had no column for it,
  so it was computed and thrown away on every refresh. The log pane below the grid
  now lists each failing check with its fix, and you can select and copy the
  command straight out of it.
- **A warning when you open the Control Panel**, if and only if 32-bit clients
  cannot see the voices. It says so, gives the command, and offers to open the
  download page. It also warns you not to read the working Test button as proof
  that your reader will work — that inference is exactly the trap.
- **Runtime detection actually checks the runtime.** It tested whether
  `dotnet.exe` existed under Program Files, which any .NET install of any version
  satisfies — including .NET 8, or an SDK. On such a machine the launcher would
  have registered the 32-bit voices and let them **fail on first Speak**, which is
  worse than not appearing: it sends you hunting an engine bug. It now looks for
  an actual `Microsoft.NETCore.App` 10.x shared framework, per architecture, via
  the location the .NET installer recorded.
- **The prerequisite is named correctly.** The engine needs the plain **.NET 10
  Runtime**, not the **Desktop** Runtime — it targets `net10.0-windows` but uses
  neither WinForms nor WPF, so its runtimeconfig asks only for
  `Microsoft.NETCore.App`. The old advice worked but sent you after a
  substantially larger download than you need.
- **INSTALL.txt leads with it.** It previously said "open any SAPI client
  (Balabolka, NVDA, Narrator)" without ever mentioning a runtime — naming, as the
  examples, the very programs that would fail.

## Upgrading

Drop the ZIP over your install and run `VibeSuperTonic.exe`. If 32-bit clients
are affected you will be told immediately.

To make 32-bit readers work:

    winget install Microsoft.DotNet.Runtime.10 --architecture x86 --force

then press **Repair all** on the Status tab. Installing both architectures is
fine and is the safe default.

## Not fixed, because it cannot be

Shipping the runtime inside the ZIP would remove the prerequisite entirely, and
it is not available to us: `dotnet publish --self-contained` on a project with
`EnableComHosting` fails with **NETSDK1128 — COM hosting does not support
self-contained deployments**. The runtime is a genuine prerequisite, so the
product's job is to say so clearly and at the right moment. That is what this
release does.

## Known limit

If you set `HKCU\SOFTWARE\VibeSuperTonic\SuppressX86Warning` to 1, the startup
warning stops appearing. There is deliberately no checkbox in the dialog — the
failure is total and silent, so the default has to be to keep saying it.

---

# VibeSuperTonic v0.2.7

*The release that makes the underline stop lying.*

Two of these fixes are the same bug wearing different hats: the engine knew which
word it was speaking, and told your screen reader a slightly different number.
The third is a setting that has had sliders, persistence, and per-voice overrides
since the day it shipped, and has never once been read.

Drop-in replacement for v0.2.5. No schema migration, no re-registration.

---

## Fixed

- **Word-boundary offsets no longer drift under pronunciation rules.** This was
  documented as a "Known quirk" in the v0.2.2 notes and is now simply gone. Rules
  and the invisible-character sanitizer both change the length of the text before
  it reaches the model, and the engine was reporting positions by adding an index
  into the *rewritten* text to the *source* offset of the fragment. One `kg` →
  `kilograms` rule shifted every following word in that sentence by seven
  characters, and the error accumulated. Highlights now resolve through a proper
  offset map.
  - The highlight *length* is right too. `kilograms` is nine characters of spoken
    text covering the two you typed, so the underline is two wide — not nine
    characters of whatever came next.
- **…and no longer drift on text with line breaks in it.** A second, independent
  offset bug found while fixing the first, and the more common of the two: chunk
  positions were recovered by searching for the chunk inside the sentence it came
  from, but the chunker normalises whitespace as it works. Any text separated by
  a newline, a tab, or two spaces — which is to say most prose — failed that
  search and fell back to a running estimate that drifted by one character per
  collapsed separator. Measured at 5 of 6 chunks wrong on newline-separated text.
- **`Max chunk chars` and `Min chunk chars` now do something.** Both have been
  sliders in **Advanced**, per-voice overrides in **Tune**, and saved to
  `settings.json` — and the chunker has always ignored them in favour of two
  hardcoded constants. They are now read. The defaults are unchanged (200 and
  100, exactly what the constants were), so if you never moved these sliders you
  will not hear any difference; a regression test pins that. **If you did move
  them, your chunk boundaries will change**, which is audible at the seams. That
  is the setting finally working, but it is worth knowing before you wonder why
  a voice you had tuned sounds slightly re-paced.
  - Values are now clamped to a sane range at the point of use. The two sliders'
    ranges overlap, so a minimum above the maximum was always selectable, and the
    settings-file import path never range-checked anything at all.
- **`settings.json` keys the Control Panel doesn't recognise are no longer
  deleted.** Settings are parsed through a source-generated serializer, which
  discards unknown properties; the launcher then writes the whole object back, so
  anything it hadn't heard of was quietly erased on the next save. Harmless while
  only one program writes the file. It stops being harmless the moment two do —
  and it already bites anyone who runs a newer build, goes back to an older one,
  and loses their newer settings with no error anywhere.

## Under the hood

For the curious, and the people who scrolled this far on principle:

- **`VibeSuperTonic.Core`.** A new platform-neutral assembly, shipped inside
  `engine\x64` and `engine\x86`, holding the text pipeline: offset mapping, the
  sanitizer, the pronunciation rule types, and the sentence chunker. It takes no
  NuGet dependencies and never will.
  - The launcher's hand-maintained *copy* of the pronunciation types is gone with
    it. There were two `Apply` implementations that were only ever *intended* to
    agree, and they compiled their regexes with different options — so the
    Pronunciations tab's **Test** pane could and did disagree with what the engine
    actually spoke. Both now run the same code.
  - Also the reason those offset bugs were found at all. Moving the code turned
    two silent arithmetic errors into 148 assertions.
- **Offsets are mapped, not computed.** `TextOffsetMap` stores one source index
  per rewritten character rather than a list of length deltas. Rules apply in
  sequence, each rewriting the previous one's output, and composing delta lists
  across passes is exactly where the subtle version of this bug lives. An array
  is obviously correct, and it is allocated only when a rule actually fires — text
  nothing touches, which is nearly all of it, allocates nothing.
- **The chunker reports its own spans.** `SentenceChunker.ChunkWithOffsets`
  returns each chunk with its position in the input, replacing the search that
  whitespace normalisation defeated. It leans on one invariant — the three passes
  only ever drop or substitute whitespace — which is pinned by a test over the
  same corpus, so a future change that breaks it fails loudly rather than
  mis-highlighting quietly.
- **Chunk boundaries are pinned to the previous implementation** by a reference
  oracle: a verbatim copy of the pre-move chunker, kept in the test project
  precisely so it can never be tidied up, run against a twelve-input corpus plus
  generated prose. Chunk seams are audible, so "it still chunks about the same"
  was not good enough.

## Upgrading

1. Drop the new ZIP over your existing install.
2. Run `VibeSuperTonic.exe` once if you want the registry's launcher path to
   refresh.

If you had customised **Max/Min chunk chars**, this is the release where those
values start taking effect — set them back to 200 and 100 to keep the old
pacing.

---

# VibeSuperTonic v0.2.2

*Still cooking — more in the oven.*

This release teaches the engine that "NOT" is not, in fact, an acronym; lets the Monitor tab count higher than one (yes, really); gives the GPU permission to fail gracefully instead of dragging your whole audio session down with it; and finally answers the question "how do I get this voice onto my phone?" with an **Export** tab that writes proper MP3 and AAC files.

Drop-in replacement for v0.2.1. No schema migration, no re-registration, no apology required.

---

## Added

- **Export tab.** A new tab between **Pronunciations** and **Benchmark** for converting text to a portable audio file you can send to a phone, tablet, or anything that plays MP3/AAC. Paste text, pick a voice, hit **Preview** to hear the first few seconds, then **Save…** to render the whole thing. Because this is an offline render, the defaults are pinned to *max quality*: TotalStep 16 (slider goes to 24), DirectML force-enabled regardless of the global GPU toggle, and the export's quality knobs don't touch your global Tune/SAPI defaults — they apply for the render and restore on completion. Pronunciation rules are honored automatically.
  - **Formats:** MP3 (up to 320 kbps) and AAC/.m4a (up to 192 kbps, the Microsoft AAC encoder's ceiling). Both are universally playable. Encoding goes through Media Foundation — zero extra binaries shipped.
  - **Chapter-length text supported.** Synthesis streams to a temp WAV and is transcoded on the fly; RAM stays bounded.
  - **GPU first, every time.** The engine's normal CPU fallback still kicks in if DirectML init genuinely can't proceed, but the export never *chooses* CPU on its own.
- **Pronunciations tab.** A new tab between **Tune** and **Benchmark** where you can tell the engine "say *this* instead of *that*" before the words ever reach the model. Per-rule **Whole word** and **Case** toggles, a master kill-switch, and a live **Test** pane so you can verify your fix before saving it. Rules persist to `<DataDir>\pronunciations.json` — share it, back it up, mail it to your friend with the same TTS quirks.
  - Stops the engine from spelling all-caps words letter by letter ("NOT" → set the replacement to `not!` and breathe a sigh of relief).
  - Handles glyphs the model has never heard of (`Bᵠ` → `B phi`).
  - Hot-reloaded on every sentence — no restart of the engine, the Control Panel, or your screen reader.

## Changed

- **The Monitor tab now shows every running engine, not just whichever one spoke last.** Telemetry moved from a single shared-memory slot to per-PID JSON files under `<DataDir>\sessions\`. Lingoes, Balabolka, NVDA, Word — all visible at once with their own live state.
- **The "Currently synthesizing" pane is no longer truncated at 4 KB.** A limit nobody asked for, finally retired alongside the shared-memory backend.
- **Reset selected** (Monitor tab) now writes a small sentinel file the engine watches for, so it can drop and rebuild its ONNX session on demand. The host process (Lingoes, etc.) does **not** need to restart.

## Fixed

- **A GPU hiccup no longer means audio death until restart.** When DirectML loses the device — Windows TDR, sleep/resume, the usual GPU drama — the engine used to politely report the error and then produce silence forever after. Now it dusts itself off, rebuilds the ONNX session, and retries the sentence. You hear a one-time blip; everything keeps working.
- **…unless the GPU is genuinely having a day.** A second device-loss inside 60 seconds flips a process-local latch that quietly rebuilds on CPU instead. Your saved settings stay GPU-on (a driver tantrum shouldn't downgrade your config); use **Reset selected** to give the GPU another shot once the driver has had its coffee. The Monitor tab's `LastError` column shows what happened.

## Upgrading

None of the work, all of the benefit:

1. Drop the new ZIP over your existing install (or use the pre-staged folder under `dist\release\VibeSuperTonic\`).
2. Run `VibeSuperTonic.exe` once if you want the registry's launcher path to refresh; otherwise, just keep going.

That's it. No `--unregister`, no UAC prompt, no clicking through migration dialogs.

---

## Under the hood

For the curious, and the people who scrolled this far on principle:

- **Pronunciations.** Rules are read by `PronunciationsCache` once per `pronunciations.json` mtime change, regexes pre-compiled, applied inside `BuildSpeakPlan` *before* chunking — so a rule can never be split across two chunks. Whole-word matching wraps the escaped match in `\b…\b`; .NET's regex treats Unicode letters (including U+1D60 modifier-letter small Greek phi) as word characters, so boundaries land correctly around exotic glyphs.
- **Export.** Two-stage pipeline. Stage 1 drives `SAPI.SpVoice` with its audio output bound to a `SAPI.SpFileStream` writing 44.1 kHz 16-bit mono WAV — the standard SAPI-to-file path, which means pronunciations, the engine's DirectML self-heal, and every other Speak-path behavior come along for free. Settings are mutated through `EngineSettingsRegistry` for the render and restored in a `finally` block (same pattern as Benchmark), so a crash mid-export never leaves your SAPI clients running at TotalStep 16. Stage 2 transcodes the WAV via Media Foundation's `SourceReader` → `SinkWriter` to MP3 (`MFAudioFormat_MP3`) or AAC (`MFAudioFormat_AAC`, raw payload type 0, AAC LC profile 0x29). Bitrates are clamped to the encoders' supported sets — the MS AAC encoder only accepts 96/128/160/192 kbps, so a request for 256 lands on 192. Zero NuGet adds: `MfApi.cs` declares the minimal COM interfaces (`IMFMediaType`, `IMFSourceReader`, `IMFSinkWriter`) with stub slots for the vtable methods we don't call.
- **Telemetry.** Per-PID JSON files at `<DataDir>\sessions\<pid>.json`, atomic tmp+rename per write. Mtime doubles as a liveness signal (>5 s old = host probably crashed). Graceful process exits delete their own file via `AppDomain.ProcessExit`.
- **DirectML self-heal.** Device-loss exceptions are caught in `SupertonicAdapter`, the shared session is disposed and rebuilt, and the failing synthesis retries once. A sliding window of loss timestamps drives the latch (threshold = 2 inside 60 s). Never persisted to disk.
- **Reset signal.** The launcher writes `<pid>.reset` next to the session file; the engine polls for it on each telemetry tick and deletes the marker after acting on it.

## Known quirk

SAPI word-boundary events (used by some screen readers to underline the spoken word) report offsets in the *original* source text. If a pronunciation rule changes the substituted text's length, the underline may land a few characters off the spoken word. Audio is unaffected — only the visual cursor tells a small lie.

---

## VibeSuperTonic v0.2.1

DSP-path overhaul. The phase vocoder shipped in v0.2.0 produced audible artifacts at higher DSP rates that no amount of parameter tuning could escape — five rounds of perceptual A/B converged on a configuration that was *the* best phase vocoder configuration for this material, and was still not good enough. This release swaps it out for **Sonic** (Bill Cook's BSD-licensed library, ported to pure C#), a pitch-synchronous overlap-add algorithm purpose-built for speech speedup. End result: the voice sounds dramatically closer to the original at 1.5×–2× DSP rate. Same SAPI surface, same install, same settings (minus the now-defunct `VocoderMode` knob).

This release is a drop-in replacement for `0.2.0`. **Everyone should re-run `VibeSuperTonic.exe` once after upgrading** — a one-shot schema migration (v4→v5) cleans the stale `VocoderMode` field out of your `settings.json`.

---

### Highlights (v0.2.1)

- **DSP path replaced: phase vocoder → Sonic (PSOLA)**. Each output pitch period is bit-perfect from the input, so the voice's spectral envelope (formants) is preserved sample-for-sample. No more "voice character changed" feeling at speed-up.
- **SIMD inner loop**. Sonic's AMDF pitch-detection inner loop (the hot path — ~225K abs-diff operations per pitch-period decision) is vectorized via `System.Numerics.Vector<int>` + `Vector.Widen` + `Vector.Abs`. 4–8× speedup on AVX2, 8–16× on AVX-512.
- **Source tree cleanup**. Phase vocoder, FFT, and the 28-mode `VocoderMode` registry knob are gone. `TimeStretch.cs` shrinks from ~500 lines to ~50 (thin wrapper over `Sonic`). Net deletion of ~700 lines.

---

### DSP (time-stretch)

#### Why the phase vocoder lost

Five rounds of user-driven perceptual A/B over the phase-vocoder configuration space:

- **Round 1**: 13 modes covering frame size, peak radius, locking on/off — winner was mode 14 (frame 2048, hop 256, radius 2, hard locking — 87.5% overlap version of Laroche-Dolson).
- **Round 2**: pushed overlap further (hop 128), tried large/small FFTs and soft Gaussian locking — saturation on overlap, distortion on the others.
- **Round 3**: peak-prominence filtering, transient-reset disable, low-magnitude bypass — the *transient reset detector was over-firing on voiced micro-onsets and adding artifacts*. Disabling it (mode 20) won.
- **Round 4**: combined "no transient reset" + "low-mag bypass" → mode 22 became the new top.
- **Round 5**: threshold sweeps below perceptual discrimination, peak tracking broke OLA continuity. Plateau confirmed.

The remaining "voice character changed" artifact was a fundamental phase-vocoder failure mode (formant smearing from bin-quantized FFT representation + harmonic-phase tracking). It is not fixable within the phase vocoder family.

#### Sonic — what changed

Pitch-synchronous overlap-add. For each detected pitch period P (via AMDF over the 65–400 Hz range covering all human speech):

- At speed *s* ≥ 2: emit one crossfaded block of length P/(s−1), consume P + P/(s−1) input samples → ratio 1/s.
- At 1 < *s* < 2: emit one crossfaded block of length P, consume 2P, then copy P·(2−s)/(s−1) input samples verbatim — interleaves compression with passthrough to land on ratio 1/s overall.
- Unvoiced regions (fricatives, breath, silence) produce a best-fit period; crossfading noise with noise is acoustically benign.

Why this beats phase vocoder for speech:

- No bin-quantized frequency representation → no inter-bin phasing.
- Each output pitch period is bit-perfect from the input → formants stay put.
- No phase-tracking math that drifts across frames.
- No analysis frame size to smear transients across.

#### SIMD pitch detection

`Sonic.AmdfDiff` widens int16 samples to int32 (`Vector<short>` arithmetic wraps modulo 65536 — would corrupt diffs above ±32767), then does abs-difference and accumulation in `Vector<int>`. JIT picks the widest SIMD register available (SSE2: 4 lanes, AVX2: 8 lanes, AVX-512: 16 lanes). Period range is 110–678 samples at 44.1 kHz, so the inner loop dwarfs the tail handler.

---

### Schema migration (v4 → v5)

- Removes the `VocoderMode` property from `EngineSettings` (was used to select among phase-vocoder variants; meaningless now). Existing `settings.json` files with `VocoderMode` and `PerVoice[*].VocoderMode` deserialize harmlessly — the field is ignored on read and dropped on next write.
- `EnsureMigrated` triggers one such write on first launch, so the user's `settings.json` sheds the stale field without waiting for a Tune-tab edit.

No other settings change. No re-registration needed. SAPI clients keep seeing the same 10 voices, same CLSID, same registry layout.

---

### Removed (v0.2.1)

- `Synth/TimeStretch.cs`: phase vocoder family (28 modes, transient detection, peak locking, low-magnitude bypass). Replaced with a ~50-line wrapper around `Sonic`.
- `Synth/Fft.cs`: in-house radix-2 Cooley-Tukey FFT. No longer used.
- `EngineSettings.VocoderMode`: the knob that selected among phase-vocoder configurations. Gone from the schema, the registry parser, the CLI `--set` parser, the Tune tab, and the launcher's preserve-on-save logic.
- Tune tab dropdown for vocoder mode (only briefly visible during the round-1 A/B work; dropped before this release).

---

### Added (v0.2.1)

- `Synth/Sonic.cs`: ~200-line port of Bill Cook's Sonic, single-stream mono int16, both speedup and slowdown branches. BSD license preserved (Cook's original C source: [waywardgeek/sonic](https://github.com/waywardgeek/sonic)).
- SIMD AMDF via `System.Numerics.Vector<int>`.

---

### Bug fixes (carried forward from v0.2.0)

See the v0.2.0 section below for the long-standing audio-buffer-cut hardening, telemetry timing, and Restart-Manager lock-probe fixes. v0.2.1 introduces no regressions in those areas.

---

## VibeSuperTonic v0.2.0

First non-spike release. The original CLI Launcher has grown into a full-featured Control Panel; the engine has user-tunable knobs, GPU acceleration, and a phase-vocoder DSP path; and the SAPI handoff is hardened against the audio-buffer-cut bugs that would clip the last word of long passages.

This release replaces the `0.1.0-spike` build entirely. **Everyone should re-run `VibeSuperTonic.exe` once after upgrading** — a one-shot schema migration runs on first launch (clears stale per-voice overrides, enables GPU by default, locks engine speed at 1.0×).

---

### Highlights (v0.2.0)

- **Control Panel GUI** replaces the CLI Launcher. Six tabs: Status, Tune, Benchmark, Monitor, Advanced, About.
- **GPU acceleration** via DirectML — opt-in, falls back to CPU automatically. Typical 2-5× speedup on iGPU, more on dGPU.
- **Phase-locked phase vocoder** for time-stretch — replaces WSOLA. Cleanly handles 0.5×–2× without the robotic / dropped-syllable artifacts the old algorithm had. *(Note: superseded by Sonic in v0.2.1.)*
- **User-tunable engine knobs** (totalStep, DSP rate, volume trim, chunking, ONNX threads…) exposed via the Tune and Advanced tabs and the registry-backed settings system.
- **Live engine telemetry** in the Monitor tab — current voice, RTF, latency, CPU%, RAM, dropped-frame counter, all updated at 5 Hz.
- **Self-fixing install** — Status tab runs 12 integrity checks (registry, model files, .NET runtime, voice tokens) with one-click Repair.

---

### Control Panel

#### New tabs

- **Status** — green/red checklist of registry and file-system integrity, with per-row Repair buttons. Identifies which processes are holding engine DLLs (Restart Manager) so you know what to close before re-installing.
- **Tune** — quality presets (Draft / Balanced / Quality / HiFi), DSP rate (0.5×–2.0×), volume trim, default voice. Per-voice overrides via a scope dropdown.
- **Benchmark** — A/B-compare presets on a passage of text. Shows RTF, CPU %, peak RAM, and a green/yellow/red verdict per preset, with an inline guide explaining what each metric means.
- **Monitor** — live engine telemetry via shared-memory ring buffer.
- **Advanced** — Tier B knobs (chunking, inter-chunk silence, rate-clamp, ONNX threads), GPU toggle, "Danger zone" with Unregister.
- **About** — version, runtime info, project link.

#### Self-fixing install flow

- Manifest-driven model downloader with SHA-256 verification (`models-manifest.json`).
- Lock-aware repairs: refuses to overwrite engine DLLs while a SAPI client is using them; tells you exactly which process to close.
- Schema migration on launch — cleans stale settings from earlier builds without surprising the user.

#### CLI preserved

- `VibeSuperTonic.exe --register` — silent install (UAC if needed)
- `VibeSuperTonic.exe --unregister` — clean uninstall
- `VibeSuperTonic.exe --repair` — runs the full integrity-check pass headless
- `VibeSuperTonic.exe --bench` — JSON-output benchmark
- `VibeSuperTonic.exe --set <key>=<value>` — script any single knob

---

### Engine

#### GPU acceleration (DirectML)

- ONNX Runtime DirectML provider, opt-in via Advanced tab. **GPU is the new default** for fresh installs; existing installs are flipped on by the v1→v2 schema migration.
- Adds ~30 MB to the engine folder (DirectML.dll). Falls back to CPU automatically if DirectML init fails (no DX12 GPU, driver too old, etc.).
- Adapter selection: due to inconsistent device-ID mapping between DXGI's `EnumAdapterByGpuPreference` and ORT's DirectML provider on some systems, the in-app adapter picker has been removed. To choose iGPU vs dGPU on a multi-adapter machine, configure **Windows Settings → System → Display → Graphics → Add VibeSuperTonic.exe → "High performance" / "Power saving"**.

#### CPU performance

- ORT SessionOptions tuned: `GraphOptimizationLevel.ORT_ENABLE_ALL`, sequential execution mode, explicit inter-op = 1.
- **Optimized-graph cache**: ORT writes its post-fusion graph to `models/onnx-optimized/` on first run. Subsequent cold starts skip the optimization pass entirely (saves 1–3 s per session load).
- ONNX intra-op and inter-op thread counts are user-tunable (Advanced tab).
- WSOLA / phase-vocoder correlation hot loops vectorized with `System.Numerics.Vector<float>` (auto-selects AVX2 / AVX-512 / NEON).

#### Settings system

- New registry-backed settings tree at `HKCU\SOFTWARE\VibeSuperTonic\Settings\` with monotonic version counter.
- Engine reads settings from a cached snapshot, invalidated only when the version DWORD bumps. Per-`Speak` cost is microseconds (one registry DWORD read).
- Per-voice override support: any knob can be overridden for a specific voice token. Auto-pruning when overrides match global defaults.
- Schema-aware migrations: each launcher build runs forward-only migrations (v0→v1 prune, v1→v2 GPU default + clear stale per-voice, v2→v3 force `engineSpeed=1.0`).

#### Telemetry (v0.2.0)

- Engine writes a snapshot to `Local\VibeSuperTonic.Telemetry` shared memory every chunk: voice, current text fragment, resolved knob values, first-byte latency, rolling RTF, pipeline depth, inter-chunk gap, CPU %, RSS, ONNX threads, underrun counter, last error.
- Monitor tab reads this at 5 Hz when active; otherwise the timer pauses.

---

### DSP (time-stretch — v0.2.0 implementation)

The DSP path is the most user-visible change in this release.

#### Phase-locked phase vocoder

- Replaces the WSOLA implementation, which dropped trailing syllables at chunk boundaries and produced robotic / metallic artifacts above 1.5× stretch.
- Operates entirely in the frequency domain (STFT → modify magnitudes / phases → ISTFT → overlap-add). No frame-similarity search, no boundary anchor, no robotic / metallic artifacts.
- **Phase locking** (Laroche-Dolson): identifies spectral peaks (typically the fundamental + its harmonics in voiced speech) and locks surrounding bins' phases to the peak's phase + the original input phase offset. Eliminates the "phasy/reverby" distortion that basic phase vocoders produce on speech.
- Frame size 2048 (~46 ms at 44.1 kHz), synth hop 512 (75% overlap, COLA-clean), peak detection radius 3 (chosen after A/B testing on speech).
- A custom radix-2 Cooley-Tukey FFT (`Synth/Fft.cs`) keeps the engine self-contained — no FFT NuGet dependency.

#### Engine speed locked at 1.0×

- The Supertonic model's duration predictor under-renders the trailing phoneme at engine speeds > 1.0×, manifesting as the last word being clipped on every chunk.
- The engine speed slider is now disabled at 1.0× and the v2→v3 migration forces existing installs to 1.0×.
- All speedup goes through the DSP rate, which the new vocoder handles cleanly across the full 0.5×–2.0× range.

#### SAPI audio handoff hardening

A long-standing class of bugs where the last word of long passages would intermittently drop is now fixed. Three changes work together:

- **Real-time write throttle** in `StreamPcm`: writes to SAPI are paced so the buffer never holds more than ~100 ms of audio. Without this, we'd hand SAPI 5+ seconds of PCM in tens of ms; the audio device pulled at real-time and couldn't catch up before SAPI's "done" signal.
- **Tail-flush silence (700 ms)** before signaling end-of-stream — pads the audio so any buffer-cut from the SAPI client lands in silence, not in the last word.
- **Drain wait** at end of `Speak`: don't return until elapsed wall-clock time ≥ total audio duration since the first SAPI Write. Floor at 500 ms.

---

### Settings & defaults

- **`engineSpeed=1.0`** locked (was per-preset varying). All speedup via DSP.
- **Default preset = Balanced** (totalStep = 6, was 4).
- **Draft preset totalStep = 4** (was 2 — too aggressive, caused syllable drops).
- **Balanced preset totalStep = 6** (was 4).
- **`UseDirectML=true`** by default (was false). Falls back to CPU automatically.

---

### Bug fixes (v0.2.0)

- Phase-1 launcher CLI works again from PowerShell — `VibeSuperTonic.exe --register` now writes its log to the parent console (was silent because of the WinExe regression).
- `MonitorTab.Refresh()` no longer overrides `Control.Refresh()`; renamed to `RefreshTelemetry()`.
- `LockProbe` Restart Manager session-key uses `StringBuilder` (correct out-buffer marshaling).
- `BenchmarkTab` always restores prior settings on cancel/error (was leaking the benchmark's preset overrides).
- `Benchmark` no longer relies on `voice.Status.RealtimePosition` (which it polled too eagerly, exiting before audio actually started).
- `MonitorTab` timer paused when the tab isn't visible; Restart Manager probe throttled to 0.2 Hz from 5 Hz.
- `EngineSettings.Save` is auto-pruning: per-voice entries that exactly match global are dropped to prevent the "stale snapshot shadowing the global" class of bugs.
- `Repair` UX: per-row Repair buttons disable the list during operation, preventing concurrent registry mutations.
- `BenchmarkTab` cancellation token sources properly disposed across runs.
- `TimeStretch` tail handling no longer drops the trailing 30–80 ms of every chunk at high stretch factors.
- GUI window default size raised to 980×740 (was 760×600); per-voice scope dropdown widened so full voice names show.
- About-tab Unregister button moved into the Advanced tab's Danger Zone, where destructive actions belong.

---

### Project links

- Repo: [Hananel-Hazan/VibeSuperTonic](https://github.com/Hananel-Hazan/VibeSuperTonic)
- Phase plan: see `lets-jump-to-phase-recursive-newell.md` (kept for historical reference; this release implements all phases through 3)

---

### Migration notes (upgrading from 0.1.0-spike)

1. Close every SAPI client (Lingoes, Balabolka, NVDA, Narrator, etc.) and any old `VibeSuperTonic.exe`.
2. Replace the entire folder with the new ZIP contents (or run `pack-zip.ps1` from this commit).
3. Run `VibeSuperTonic.exe` once. The schema migration runs silently:
   - All per-voice overrides are cleared (legacy snapshots can shadow global with stale values).
   - `UseDirectML` is set to `true` (engine falls back to CPU if DML init fails).
   - `EngineSpeed` is forced to `1.0`.
4. Open the Status tab; click **Repair All** if anything is red.
5. (Optional) Open Windows Settings → System → Display → Graphics → Add `VibeSuperTonic.exe` → set **High performance** if you want the dGPU on a multi-adapter machine.

No breaking changes to SAPI clients — they continue to see 10 voices (M1–M5, F1–F5) registered identically.

---

### Known limitations (v0.2.0 — see v0.2.1 for updates)

- DSP rate >2.0× is clamped — phase vocoder quality degrades sharply past that. *(v0.2.1: same cap, different reason — Sonic's crossfade quality degrades past 2×.)*
- DirectML adapter selection is "the one Windows picks" — multi-adapter laptops use Windows Graphics Settings to choose, not an in-app picker.
- First synthesis after a cold start takes 2–5 s (ONNX model load, ~380 MB) on CPU; less on GPU. Subsequent syntheses are fast.
- The Supertonic model has no pitch-control parameter; pitch follows the model's voice embedding. SSML `<prosody pitch>` is ignored.
- Phoneme overrides (`<phoneme>`) are not supported by Supertonic.
