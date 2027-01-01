<p align="center">
  <img src="build/vibesupertonic.png" alt="VibeSuperTonic icon" width="128">
</p>

<h1 align="center">VibeSuperTonic</h1>

<p align="center">
  <b>Offline neural text-to-speech for Linux and Windows. Select text, press a key, and a natural voice reads it aloud.</b><br>
  Five neural voice engines, 311 downloadable voices, zero cloud, zero subscriptions — and a real screen-reader voice for Orca, NVDA and Narrator.
</p>

<p align="center">
  <a href="https://snapcraft.io/vibesupertonic"><img alt="Get it from the Snap Store" src="https://snapcraft.io/static/images/badges/en/snap-store-black.svg" height="48"></a>
  <a href="https://flathub.org/apps/io.github.hananel_hazan.VibeSuperTonic"><img alt="Get it on Flathub" src="https://flathub.org/api/badge?svg&locale=en" height="48"></a>
  <a href="#appimage"><img alt="Download the AppImage" src="https://docs.appimage.org/_images/download-appimage-banner.svg" height="48"></a>
  <a href="#windows"><img alt="Download for Windows" src="https://img.shields.io/badge/Download%20for-Windows-0078D6?style=for-the-badge&logo=windows&logoColor=white" height="48"></a>
</p>

<p align="center">
  <a href="#snap-ubuntu-app-center-and-kubuntu-discover"><img alt="Snap: stable" src="https://img.shields.io/badge/snap-stable-82BEA0?logo=snapcraft&logoColor=white"></a>
  <a href="#flatpak-flathub-and-kubuntu-discover"><img alt="Flatpak: Flathub" src="https://img.shields.io/badge/Flatpak-Flathub-4A86CF?logo=flathub&logoColor=white"></a>
  <a href="#tarball"><img alt="Tarball" src="https://img.shields.io/badge/tar.gz-portable-555555?logo=gnu&logoColor=white"></a>
  <a href="#windows"><img alt="Windows: SAPI 5" src="https://img.shields.io/badge/Windows-SAPI%205-0078D6?logo=windows&logoColor=white"></a>
  <br>
  <a href="https://github.com/Hananel-Hazan/VibeSuperTonic/actions/workflows/build.yml"><img alt="Build" src="https://github.com/Hananel-Hazan/VibeSuperTonic/actions/workflows/build.yml/badge.svg"></a>
  <a href="#license"><img alt="License: MIT source, GPL-3.0-or-later Linux packages" src="https://img.shields.io/badge/license-MIT%20%2F%20GPL--3.0%2B-blue"></a>
  <img alt="Category: Accessibility" src="https://img.shields.io/badge/category-Accessibility-8A2BE2">
  <a href="#calling-ai-riders-and-ai-agents"><img alt="AI riders and agents welcome" src="https://img.shields.io/badge/AI%20riders%20%26%20agents-welcome-ff69b4?logo=robotframework&logoColor=white"></a>
  <img alt="Works offline" src="https://img.shields.io/badge/cloud-none%2C%20runs%20offline-success">
  <a href="https://github.com/sponsors/Hananel-Hazan"><img alt="Sponsor on GitHub" src="https://img.shields.io/badge/sponsor-%E2%9D%A4-EA4AAA?logo=githubsponsors&logoColor=white"></a>
</p>

---

> **Heads up: this is my first vibe-coding project.** I've wanted a good neural voice on my desktop for a long, long time and never had a free weekend. Huge thanks to the people who made the actually-hard parts (the models): [Supertone](https://supertone.ai/) for [Supertonic](https://github.com/supertone-inc/supertonic), [Rhasspy](https://github.com/rhasspy/piper) for Piper, [Phonikud](https://huggingface.co/Phonikud/phonikud-onnx), [Kokoro 82M](https://huggingface.co/onnx-community/Kokoro-82M-v1.0-ONNX-timestamped), [Phonon 31M](https://huggingface.co/onnx-community/phonon-31m-en-ONNX), and [BlueTTS V3](https://huggingface.co/notmax123/BlueV3-onnx). And a shout-out to Claude, who in roughly one day of pair-debugging turned "I want this" into a thing that ships, and who has since spent many more days finding out exactly how many ways a sandbox can say "Permission denied".
>
> **Work in progress, please be gentle.** It is still missing a few things (listed [honestly below](#what-it-cant-do-yet)). It can also do a surprising number of things, which is most of the rest of this page.

## What is it?

**VibeSuperTonic is a local text-to-speech app.** Select text anywhere — in a browser, a PDF, an email, or a terminal — and press **Ctrl+`**. It reads the text aloud in a natural neural voice and highlights each word in a small Reader window as it goes. **Ctrl+~** makes it stop, which you'll want at some point.

<p align="center">
  <img src="docs/screenshots/reading.gif" alt="The Reader window highlighting each word as VibeSuperTonic reads it aloud" width="900">
</p>

All speech synthesis runs right on your own computer. There is no account, no cloud, no API key, and no subscription — the text you read is never sent anywhere.

It is built to serve two groups equally well:

- **Anyone who would rather listen** — for long articles, proofreading your own writing, tired eyes, dyslexia, or learning a new language.
- **Screen-reader users.** On Linux it installs as a [Speech Dispatcher](https://freebsoft.org/speechd) module for **Orca** and any speechd client; on Windows it registers as a native **SAPI 5 / OneCore** voice for **NVDA**, **Narrator**, **Balabolka**, and every other SAPI reader.

## Hear it

Recorded straight from the snap with `vibesupertonic.ctl render`: no editing and no cherry-picking, just the first take.

| Voice | Language | Sample | What it says |
| --- | --- | --- | --- |
| Supertonic **F1** | English | [▶ listen](docs/voices/supertonic-F1-en.mp3) | "Hi. I'm a neural voice, and I live on your Linux desktop…" |
| Supertonic **M1** | English | [▶ listen](docs/voices/supertonic-M1-en.mp3) | The opening of *Twenty Thousand Leagues Under the Sea* |
| Supertonic **F3** | English | [▶ listen](docs/voices/supertonic-F3-en.mp3) | "I can't do everything yet. But I'm fast, I'm free…" |
| Supertonic **M3** | English | [▶ listen](docs/voices/supertonic-M3-en.mp3) | A confession about how this project was built |
| Supertonic **F2** | French | [▶ listen](docs/voices/supertonic-F2-fr.mp3) | "Bonjour. Je peux aussi parler français…" |
| Supertonic **M2** | German | [▶ listen](docs/voices/supertonic-M2-de.mp3) | "Guten Tag. Ich spreche auch Deutsch… Fast." |

GitHub opens each file on its own page; press **View raw** there to play it. For the 66 Piper + Phonikud voices, Rhasspy keeps a [sample page for the Piper catalog](https://rhasspy.github.io/piper-samples/).

<table>
  <tr>
    <td><img src="docs/screenshots/reader.png" alt="Reader tab: the text being read, with the current word highlighted"></td>
    <td><img src="docs/screenshots/voices.png" alt="Voices tab: downloadable neural voices, each showing its size and licence before download"></td>
    <td><img src="docs/screenshots/tune.png" alt="Tune tab: engine, voice, language, speed, pitch, and quality settings"></td>
  </tr>
  <tr>
    <td align="center"><b>Reader</b>: follow along, click a word to jump there</td>
    <td align="center"><b>Voices</b>: five engines, licence shown before download</td>
    <td align="center"><b>Tune</b>: for all voices, one engine, or one voice</td>
  </tr>
</table>

## Pick a voice engine

VibeSuperTonic ships with **zero bundled voice weights** so the installer stays small and you only download the voices whose licence you accept. Every download is pinned by SHA-256 and verified before use. **Supertonic is completely optional** — you can run purely on Apache-2.0 / MIT / permissive engines if you prefer.

Not sure where to start? Here is how the five engines compare:

| Engine | Voices | Languages | Download / RAM | Licence | Best for |
| --- | --- | --- | --- | --- | --- |
| **Phonon 31M** | 166 | English (many accents & characters) | 79 MB INT8 (~150 MB RAM) · 158 MB FP32 (~260 MB RAM) | Apache-2.0 | **Instant response & low RAM.** True streaming (~50 ms time-to-first-audio on CPU, ~25 ms first audio block) with snappy mid-stream pause and cancel. |
| **Kokoro 82M** | 54 | 8 languages (US/UK EN, ES, FR, HI, IT, PT, ZH, JA) | 88 MB INT8 (~220 MB RAM) · 310 MB FP32 (~710 MB RAM) | Apache-2.0 | **Warm voices & exact word highlighting.** Emits exact per-word timestamps that stay aligned across speed, pitch, and resampling. |
| **Piper + Phonikud** | 66 | 36 locales / 31 languages (incl. pure-C# Hebrew) | ~20–130 MB per voice (median 60 MB, ~180 MB RAM); Hebrew Phonikud adds 294 MB diacritizer | Per-voice (mostly CC0/permissive, 11 non-commercial); Phonikud ONNX is MIT | **Broad language coverage & fast CPU speed.** Tiny per-voice downloads; includes pure-C# unpointed Hebrew (`he_IL-shaul-phonikud`) with zero `espeak-ng` needed. |
| **Supertonic 3** | 10 styles (`M1`–`M5`, `F1`–`F5`) | 31 languages | 383 MB (~650 MB RAM) | OpenRAIL-M | **One voice across 31 languages.** Natural 44.1 kHz prosody and multilingual coverage from a single download. |
| **BlueTTS V3** | 15 built-in + **your own clones** | 6 languages (HE, EN, ES, IT, DE, RU; Yiddish via HE) | 205 MB INT8 (~475 MB RAM) · 386 MB FP32 (~720 MB RAM) · optional Hebrew G2P 297 MB & cloner 129 MB | MIT acoustic/cloning graphs + OpenRAIL-M vocoder + CC BY 4.0 voices | **Inline Hebrew + English & offline voice cloning.** Reads mixed Hebrew/English sentences seamlessly in one voice, and clones a custom voice locally from an 8–10 s WAV clip. |

**Quick recommendations:**
- Want fast, natural English with permissive licensing? Start with **Kokoro 82M** (`af_heart`) or **Phonon 31M** (`default`).
- Reading Hebrew or mixed Hebrew/English? Try **BlueTTS V3** (inline HE/EN + optional `RenikudPlus` Hebrew pack) or **Piper Phonikud** (`he_IL-shaul-phonikud`).
- Need 30+ European/Asian languages? Install **Supertonic 3** or pick individual **Piper** voices.

## What it can do

It can do more than you'd expect from something that started as a weekend project and then took over a lot of weekends.

### Reading & voices
- 🗣️ **Five offline neural engines, 311 downloadable voices.** Mix and match voices across **Supertonic 3**, **Piper + Phonikud**, **Kokoro 82M**, **Phonon 31M**, and **BlueTTS V3** on both Linux and Windows.
- 🎙️ **Offline voice cloning.** Clone a voice locally from an 8–10 second WAV sample in BlueTTS V3 (`reference_encoder.onnx`), either from the Voices tab or via `vst-ctl voice clone`. Nothing is uploaded anywhere.
- 🌍 **Mixed-language reading & RTL support.** Turn on *Detect language* to route each script (Hebrew, Arabic, Cyrillic, Greek, Korean, Japanese, Chinese, Devanagari, Latin) in a mixed-language paragraph to its own installed voice, or use BlueTTS V3 for seamless inline Hebrew/English. The Reader window supports right-to-left (RTL) layout and Hebrew niqqud / geresh / gershayim word highlighting.
- 🧹 **Smart text cleanup (on by default).** Reads URLs as "URL link" instead of spelling them out, speaks `[label](url)` as its label, strips Markdown syntax, dividers, and emojis, summarizes fenced code blocks, expands PDF ligatures (`ﬁ`, `ﬂ`), and shortens long hashes, UUIDs, and deep file paths. Opt-in toggles also clean `[1]` citations, chat timestamps, quoted email threads, and `camelCase` identifiers. Every rule is customizable in the **Tune** tab, and word highlighting stays lined up with your original text.
- 📖 **Pronunciation dictionary — per-language & optional regex.** Teach it that "Tcl" is "tickle", that "kg" is "kilograms", or how to pronounce a colleague's name. Rules can target a single language or all languages, and an optional per-rule **Regex** toggle supports capture-group replacements (`$1`, `$2`) and blank replacements (e.g. skipping parenthetical text) with a 500 ms safety timeout, live test preview, word-offset preservation, and JSON import/export.

### Controls & workflow
- 👀 **Interactive Reader window.** Highlights each word as it speaks, shows sentence progress and time remaining, lets you click any word to jump there, accepts drag-and-drop `.txt` files, and includes *Paste & read* and *Read clipboard* buttons.
- ⌨️ **Global hotkeys & dedicated Shortcuts tab (Linux).** ``Ctrl+` `` reads the selection (or stops if pressed again on the same selection), `Ctrl+~` stops, and six `Ctrl+Alt` keys pause/resume (``Ctrl+Alt+` ``), change speed (`Ctrl+Alt+=` / `Ctrl+Alt+-`), jump by sentence (`Ctrl+Alt+PgDn` / `Ctrl+Alt+PgUp`), and read the clipboard (`Ctrl+Alt+~`). The **Shortcuts** tab shows all eight bindings, opens native live shortcut configuration on Plasma 6 / GNOME 48+ (and edits live on Cinnamon), gives a clean copyable host command for sandboxed packages, and lets you toggle **Start at login** autostart.
- 🎧 **Headphone & desktop media controls (Linux, MPRIS2).** Play/pause, stop, and next/previous sentence work from headphone buttons and KDE/GNOME media widgets while reading. VibeSuperTonic claims media controls *only while reading* so it never steals keys from your music player when idle, and shows `"Reading aloud"` by default unless you opt in to displaying text snippets.
- 🎛️ **Fine-grained tuning.** Speed up to 2× without the chipmunk effect (pitch-preserving Sonic time-stretch), duration-preserving pitch shift (−6 to +6 semitones on both Linux and Windows), quality/CFG presets, INT8/FP32 model precision, silence trimming, volume trim, and optional sound cues (earcons). Settings can apply to **all voices**, **one engine**, or **one voice**.
- 💾 **Export tab with chapter splitting.** Render articles or books to **WAV**, **MP3**, **AAC (`.m4a`)**, or **FLAC** with selectable bitrate and a *Read* preview button. Inputs over ~2 million characters split automatically (or on demand with `--split-chapters`) on headings, `---` dividers, and blank lines into numbered chapter files (`book-01.mp3`, `book-02.mp3`, …). Snap and Flatpak ship a tiny bundled LGPL `ffmpeg` so export works inside the sandbox.

### Accessibility, performance & privacy
- 🦮 **A Speech Dispatcher module for Orca.** Refuses to register while no voice is installed, and **puts every other synthesizer back** (undoing itself automatically if any existing voice disappears). Adding one module the naive way removes all the others, and a blind user's desktop going quiet is the worst bug this project can ship.
- ⚡ **Keystroke echo stays on espeak-ng.** We measured a single letter at 383 ms with a neural voice vs 4 ms with espeak-ng. Typing echo goes to the instant voice and reading goes to the neural voice — a decision made from a measurement.
- 🧮 **Auto-tuned, GPU-ready, memory-bounded.** Measures your machine once per engine to pick CPU threads or GPU (**CUDA**, **Intel OpenVINO**, and **Vulkan/WebGPU** on Linux; **DirectML** on Windows) with automatic CPU fallback. Background startup preload warms your active voice right after the daemon starts, a shared LRU memory budget caps multi-engine RAM, and automatic idle unload (default 5 min) frees memory when you're done reading.
- 🔄 **In-app update checking & redacted diagnostics.** Checks GitHub Releases on Linux (with one-click apply for AppImage, and a notification/tray prompt for held Snap refreshes) and Windows (verified ZIP download banner) — configurable to *Notify*, *Auto*, or *Off*. `vst-ctl diagnostics --bundle` (Linux) and `VibeSuperTonic.exe --diag` (Windows) create bug-report ZIPs with what you read left out.
- 🖥️ **A fast NativeAOT CLI (`vst-ctl`) & Windows SAPI 5.** Scriptable speech, playback control, voice management, voice cloning, rendering, and diagnostics on Linux; native 64-bit & 32-bit SAPI 5 + OneCore engine with a 9-tab Control Panel on [Windows](#windows).
- 🔒 **Private by design.** Everything you read stays on your computer. The only network activity is downloading voices you explicitly accept from Hugging Face, the optional Linux GPU installer if you run it, and the daily GitHub release check (which sends no telemetry and can be turned **Off** in the About tab).

## What it can't do (yet)

These are the limits and rough edges, stated plainly so you don't find them the hard way:

- 🚫 **GNOME on Wayland can't read your selection with the hotkey.** That's stock Ubuntu's default desktop. Reading the selection needs the `ext-data-control` protocol, and GNOME declines to implement it for security reasons. The Reader window, *Paste & read*, the screen-reader voice, and `vst-ctl speak` all still work there. X11 works, and so do KDE Plasma (Kubuntu) and wlroots compositors on Wayland.
- ⏱️ **Cold model loads still pause briefly on CPU.** The daemon now preloads and warms your active voice in the background as soon as it starts (and at login if autostart is enabled), so warm presses start quickly — ~50 ms on Phonon and well under a second on most engines. A brand-new launch right after boot, waking after an automatic idle unload, or switching to a large FP32 model still pauses roughly 0.5–2 seconds on CPU while the model loads into memory.
- 🧷 **In the snap and the Flatpak, the hotkeys and the screen reader take one terminal command.** A sandbox isn't allowed to change your desktop's shortcuts or Speech Dispatcher's configuration, and we'd rather ask you than ask the store for scary permissions. The **Shortcuts** and **Status** tabs show the exact command with a one-click Copy button (also listed [below](#snap-ubuntu-app-center-and-kubuntu-discover)).
- 🔁 **On legacy KDE shortcut bindings you need to log out and back in once**, because KDE's desktop shortcut file is read at login (Plasma 6's native GlobalShortcuts portal applies changes live).
- 📦 **After a snap update, the screen-reader voice keeps running the old version until you next log in.** Speech Dispatcher never restarts a voice module, so we can't swap it underneath you. Updates wait until you choose **Update now** in the notification or tray menu (or until snapd applies them within 14 days).
- 🎵 **No SSML `<phoneme>` tags yet.** Pitch shifting (−6 to +6 semitones) works on both Linux and Windows, while `<phoneme>` tags are not yet parsed; use the **Pronunciations** tab (plain or regex rules) for custom words.
- 🧪 **Orca works on Kubuntu, but it hasn't had a daily screen-reader user yet.** Someone who lives in Orca will notice things we don't. [We'd love your report](#calling-ai-riders-and-ai-agents).
- 🪟 **The Windows binaries are unsigned**, so SmartScreen will look at you suspiciously on first run.

## Install

### Snap (Ubuntu App Center and Kubuntu Discover)

```bash
sudo snap install vibesupertonic
```

Then, once, in a terminal:

```bash
bash /snap/vibesupertonic/current/sandbox-setup.sh bind              # the hotkeys
bash /snap/vibesupertonic/current/sandbox-setup.sh speechd-install   # the screen reader voice (optional)
```

Log out and back in on KDE (when using desktop shortcuts). The first time you open the app it lets you pick and download voices from any of the five engines. Models and settings live in `~/snap/vibesupertonic/common` and survive updates.

When snapd stages an update, the daemon shows a notification and tray menu item (**Update now** / **Later**); picking **Update now** stops the app so snapd can apply it (or snapd auto-applies within 14 days). For an unattended `sudo snap refresh vibesupertonic` while it's running, stop the processes first (`vibesupertonic.ctl shutdown`, `systemctl --user stop speech-dispatcher.service`, and close the window).

### Flatpak (Flathub and Kubuntu Discover)

Install from [Flathub](https://flathub.org/apps/io.github.hananel_hazan.VibeSuperTonic):

```bash
flatpak install flathub io.github.hananel_hazan.VibeSuperTonic
```

Then, once, in a terminal:

```bash
bash "$(flatpak info --show-location io.github.hananel_hazan.VibeSuperTonic)/files/lib/vibesupertonic/sandbox-setup.sh" bind              # the hotkeys
bash "$(flatpak info --show-location io.github.hananel_hazan.VibeSuperTonic)/files/lib/vibesupertonic/sandbox-setup.sh" speechd-install   # the screen reader voice (optional)
```

Log out and back in on KDE (when using desktop shortcuts). Models and settings live in `~/.var/app/io.github.hananel_hazan.VibeSuperTonic/data` and survive updates. A standalone `.flatpak` bundle is also on the [Releases page](https://github.com/Hananel-Hazan/VibeSuperTonic/releases/latest).

### AppImage

One file, no installation and no sandbox. Download `VibeSuperTonic-<version>-x86_64.AppImage` from [Releases](https://github.com/Hananel-Hazan/VibeSuperTonic/releases), then:

```bash
chmod +x VibeSuperTonic-*-x86_64.AppImage
./VibeSuperTonic-*-x86_64.AppImage                    # opens the window
./VibeSuperTonic-*-x86_64.AppImage bind               # the hotkeys
./VibeSuperTonic-*-x86_64.AppImage speechd-install    # optional: the screen reader voice
./VibeSuperTonic-*-x86_64.AppImage store              # where your voices and settings are
```

Out of the box, voices and settings go in a `VibeSuperTonic/` folder right beside the file. AppImage installs also support verified in-app self-updates from the **About** tab or update banner (`vst-ctl update check` / `vst-ctl update apply`).

#### Fully portable: a folder you can carry around

For a USB stick, a synced folder, or a second machine, give the AppImage a **fixed name** and a **portable home**: a folder named after the file plus `.home`. The AppImage runtime then points `$HOME` there, so everything the app would have written into your home directory stays in that folder too.

```bash
mkdir -p ~/Apps/VibeSuperTonic && cd ~/Apps/VibeSuperTonic
mv ~/Downloads/VibeSuperTonic-*-x86_64.AppImage VibeSuperTonic.AppImage
chmod +x VibeSuperTonic.AppImage
mkdir VibeSuperTonic.AppImage.home     # or: ./VibeSuperTonic.AppImage --appimage-portable-home
./VibeSuperTonic.AppImage
```

```
~/Apps/VibeSuperTonic/
├── VibeSuperTonic.AppImage
├── VibeSuperTonic.AppImage.home/     everything it would have put in ~
└── VibeSuperTonic/                   voices, settings, pronunciations
```

- **Why the fixed name:** the runtime finds `.home` by the file's *exact* name. Keep the version number in it, and the next version's file starts with a new, empty home. To upgrade, use the in-app updater or stop the daemon (`./VibeSuperTonic.AppImage ctl shutdown`) and replace the file, keeping the name.
- **Moving the folder:** move all of it, then run `./VibeSuperTonic.AppImage bind` once in the new place.
- **What stays outside:** two registrations that belong to your desktop, not to the app: the hotkeys and the screen-reader voice. The desktop only ever looks for them in your real home, so `bind` and `speechd-install` write them there even under a portable home. That's on purpose.

It is listed on [AppImageHub](https://appimage.github.io/), the AppImage catalog (`AppImage/appimage.github.io#10295`).

### Tarball

The portable folder that every other Linux package is built from:

```bash
tar -xzf VibeSuperTonic-<version>-linux-x64.tar.gz
cd VibeSuperTonic
./install.sh          # binds the hotkeys and adds a menu entry; pass --autostart to load at login
./speechd-install.sh  # optional: the screen reader voice
```

**Stop the daemon before replacing the AppImage or the tarball.** Linux lets you overwrite a running program, and the result is a new file on disk with the old one still answering every hotkey press. `install.sh` does this for you; by hand it's `./vst-ctl shutdown`.

### Requirements (Linux)

- x86_64, glibc 2.34 or newer: Ubuntu 22.04+, Kubuntu 22.04+, Linux Mint 21+, Debian 12+, Fedora 35+, RHEL 9+
- PulseAudio or PipeWire
- X11, or Wayland on KDE Plasma or a wlroots compositor (see [the GNOME note](#what-it-cant-do-yet))
- **Disk & RAM depend on which engine(s) you install:** lightweight engines like **Piper** (~60 MB disk, ~180 MB RAM), **Phonon 31M INT8** (79 MB disk, ~150 MB RAM), or **Kokoro 82M INT8** (88 MB disk, ~220 MB RAM) run comfortably on modest machines. **Supertonic 3** (optional) needs ~383 MB on disk and ~650 MB of RAM; **BlueTTS V3 INT8** needs ~205 MB on disk (~475 MB RAM).
- **Nothing to preinstall.** No .NET, no Python, and no espeak. Every release is started in CI inside a bare `ubuntu:22.04` container with no display, no audio device, and no models, so "it runs on a supported distro" is something we test rather than something we claim.

## Using it

| Action / Command | What it does |
| --- | --- |
| **Ctrl+`** | read the selection, interrupting whatever is playing (on KDE with a Hebrew layout **Ctrl+;** is bound too; pressing again on the same selection stops) |
| **Ctrl+~** | stop |
| **Ctrl+Alt+`** | pause or resume (KDE Hebrew alternate **Ctrl+Alt+;**) |
| **Ctrl+Alt+=** / **Ctrl+Alt+-** | 10% faster / 10% slower |
| **Ctrl+Alt+PgDn** / **Ctrl+Alt+PgUp** | next / previous sentence |
| **Ctrl+Alt+~** | read the clipboard |
| Tray icon & media keys | open the window, read the selection, pause/resume, control via headphone buttons (MPRIS2), or apply a pending snap update |
| `vst-ctl speak "text"` | say something from a script (pass `--voice ID` / `--language CODE` to pick any installed voice) |
| `vst-ctl pausetoggle` / `rate +1\|-1\|reset` / `seek --sentence +1\|-1` | control active playback |
| `vst-ctl read --clipboard` | read the clipboard directly |
| `vst-ctl render --voice kokoro:af_heart --out book.mp3 --split-chapters --stdin` | render speech to WAV, MP3, AAC (`.m4a`), or FLAC (`--out` or stdout for WAV), optionally split into chapters |
| `vst-ctl voices` | list installed voices and all 311 downloadable voices across the five engines |
| `vst-ctl voice install <id> --accept-licence` / `voice remove <id>` | install or remove any catalog voice (e.g. `kokoro:af_heart`, `phonon:default`, `bluetts:adam`, `en_US-lessac-medium`, `bluetts:hebrew`) |
| `vst-ctl voice clone <name> <sample.wav> --accept-licence` | clone a local 8–10 s WAV clip into a local BlueTTS V3 voice |
| `vst-ctl diagnostics` / `diagnostics --bundle` / `config` | inspect runtime diagnostics, export a text-redacted bug-report ZIP, or print active configuration |
| `vst-ctl update check` / `update apply` | check GitHub Releases for updates (and apply verified AppImage updates) |
| `spd-say -o vibesupertonic "hello"` | test the Speech Dispatcher screen-reader module |

In the snap the client is called `vibesupertonic.ctl`.

The Linux window has **eight tabs**: **Reader**, **Voices**, **Tune**, **Pronunciations**, **Export**, **Shortcuts**, **Status**, and **About**. The **Voices** tab shows each voice's licence *before* anything downloads (including the 11 non-commercial Piper/Phonikud voices and OpenRAIL-M models).

## Windows

The project started here: a **portable SAPI 5 & OneCore engine** (`x64` and `x86`) that shows up in any SAPI 5 client — Balabolka, NVDA, Microsoft Narrator, System.Speech, Edge Read Aloud, and Lingoes. It supports all five offline neural engines (**Supertonic 3**, **Phonikud Hebrew**, **Kokoro 82M**, **Phonon 31M streaming**, and **BlueTTS V3** with offline voice cloning) with full SAPI events (word and sentence boundaries, exact Kokoro timings, bookmarks, SSML `<prosody rate>` and `<pitch>`, sentence skip), while the Windows ZIP itself stays **100% MIT + Apache-2.0** (zero `espeak-ng`/GPL and zero bundled weights).

The Windows **Control Panel** (`VibeSuperTonic.exe`) has **nine tabs**: **Status**, **Voices**, **Tune**, **Pronunciations** (with per-language and optional regex rules), **Export**, **Benchmark**, **Monitor**, **Advanced**, and **About** (with in-app GitHub update checking).

**Install:** download `VibeSuperTonic-<version>-win.zip` from [Releases](https://github.com/Hananel-Hazan/VibeSuperTonic/releases), extract it anywhere, run `VibeSuperTonic.exe`, install whichever voice(s) you want on the **Voices** tab (Supertonic is optional), and register them with one UAC prompt (or press **Repair all** on the **Status** tab). After that the folder is fully portable.

### ⚠️ You probably need the 32-bit runtimes too

The engine loads **inside** your reader, so it needs .NET 10 and the Visual C++ runtime **in the same bitness as that program**, not the same bitness as Windows. Most SAPI clients are still 32-bit.

```powershell
winget install Microsoft.DotNet.Runtime.10
winget install Microsoft.VCRedist.2015+.x64
winget install Microsoft.DotNet.Runtime.10 --architecture x86 --force
winget install Microsoft.VCRedist.2015+.x86
```

| Missing | Symptom |
| --- | --- |
| .NET 10 runtime (x86) | The reader lists **no** VibeSuperTonic voices at all |
| Visual C++ runtime (x86) | The voices **are** listed, and are **silent** |

In both cases the Control Panel's own Test button keeps working, because the Control Panel is 64-bit and self-contained. That looks exactly like "the app is fine, my reader is broken". The Control Panel detects which runtime is missing and offers to install it. After installing, press **Repair all** and restart your reader.

(Why not bundle the runtime? `NETSDK1128: COM hosting does not support self-contained deployments.` .NET doesn't allow it for this kind of component.)

**Other Windows notes.** GPU acceleration uses DirectML (for GPU-eligible full-precision engines, with automatic CPU fallback) and is on by default. To choose between an integrated and a dedicated GPU, go to *Settings → System → Display → Graphics*. For bug reports, run `VibeSuperTonic.exe --diag` to generate a text-redacted diagnostics ZIP bundle (if building from source and you also want the SAPI word-boundary verification tool `tools\VibeSuperTonic.TestHarness.exe`, pass `-IncludeTestHarness` to `pack-zip.ps1`). To uninstall, use *Advanced → Danger zone → Unregister* (or `VibeSuperTonic.exe --unregister`), then delete the folder.

## Calling AI riders and AI agents

**This is an accessibility tool, and it needs more hands, including hands that type through an AI.**

It was built by one human and one AI, and it shows in the best way: every fix in the history came with a reason, and every check was deliberately broken once to prove it can fail. If you're an **AI rider** (a human who builds with Claude, Copilot, Cursor, Codex, Aider or whatever you ride), or an **AI agent** working for one, this project is a good place to point your model.

**Where to start.** These are real, open, and useful to real people:

- 🦮 **Use it with Orca for a day** and tell us what a screen-reader user notices. It works on Kubuntu, but only a daily user finds the things that matter. This is the most valuable contribution there is, and it needs a human ear. An agent can prepare the test plan.
- 🐧 **The Flatpak on KDE/Wayland:** window opening, tray icon, export, and Wayland selection source were verified in 0.2.18; pressing the Flatpak hotkey on Plasma/Wayland, the tray icon after logout/login, and Orca through the Flatpak module still need desktop testing.
- 🔁 **Move the screen-reader voice to a new snap version without a logout.** speech-dispatcher 0.12 never restarts a module that exits (we measured it), so this probably means a change in speech-dispatcher itself. That would be a good upstream contribution.
- 🖥️ **Handle a stale `XAUTHORITY` on X11** for a daemon that outlived a logout. The window and X11 selection capture both already follow the latest client's `XAUTHORITY` (`NativeXAuthority`, applied in `DaemonServer`). What remains open: other X11 paths (for example the clipboard fallback) are not re-checked, and none of it has been tried across a real logout. Verify before closing.
- 🪟 **Bare-metal Windows DirectML GPU & catch-up polish** in [docs/WINDOWS-PLAN.md](docs/WINDOWS-PLAN.md) (plus signed Windows binaries).
- 🌍 **Pronunciation dictionaries** for more languages.

**House rules, for humans and models alike:**

1. **Read [CLAUDE.md](CLAUDE.md) first.** It's the project's short brief for AI agents, and it works for any model, not only Claude. How releases are built, and why each check exists, is in the [release skill](.claude/skills/release/SKILL.md), which is plain Markdown that any agent or human can read. Then read [docs/TESTING-PLAN.md](docs/TESTING-PLAN.md) before adding a test.
2. **A check that has never been seen failing is not evidence.** When you add an assertion, break the thing it guards once and watch it catch the break. Then say so in the PR.
3. **Silence is the worst bug.** For a blind user, a voice that quietly says nothing is worse than a crash with an error message. Treat anything that can fail silently as severe.
4. **Never test Speech Dispatcher changes against your own `~/.config/speech-dispatcher`.** Use the harness in [spike/speechd-s4-install/](spike/speechd-s4-install/README.md), which redirects `XDG_CONFIG_HOME` precisely so that a mistake doesn't turn somebody's screen reader off.
5. **Ship with the packaging scripts, not with a bare `dotnet publish`.** The scripts in [build/](build/) are what make an artifact installable.
6. **Say in your PR that an AI helped.** It isn't a confession, it's useful context: it tells a reviewer to check the claims rather than the typing. Commit trailers like `Co-Authored-By:` are welcome.
7. **Keep the dependencies few.** `VibeSuperTonic.Core` has zero NuGet packages and zero reflection/P/Invoke; `VibeSuperTonic.Onnx.Shared` stays GPL/espeak-free; the Linux window adds Avalonia and nothing else; and the daemon has to start on a machine with no display at all.

Agents: the design notes, the handoffs and the reasoning behind every decision are in [docs/](docs/). A human reviews everything before it merges, so be bold in the branch and honest in the description.

## Support the project

VibeSuperTonic is free, and it will stay free. If it reads to you every day and you'd like to say thanks, you can [sponsor it on GitHub](https://github.com/sponsors/Hananel-Hazan). A bug report, a pull request, or a report from a screen-reader user is worth just as much.

## Building from source

**Linux.** You need the .NET 10 SDK (and Rust for `build-polyg2p.sh`). The packers publish, compose, check and archive in one go:

```bash
git clone https://github.com/Hananel-Hazan/VibeSuperTonic.git
cd VibeSuperTonic
bash build/build-espeak.sh                  # builds espeak-ng; ~2 min, only when stale
bash build/build-polyg2p.sh                 # builds Apache-2.0 polyg2p FFI; needs Rust
bash build/pack-tar.sh                      # dist/VibeSuperTonic-<version>-linux-x64.tar.gz
bash build/pack-appimage.sh                 # built from the tarball's tree
bash build/pack-snap.sh                     # needs snapcraft
bash build/pack-flatpak.sh                  # needs flatpak-builder
```

The tarball packer runs a set of assertions against what it built: matching versions, no bundled models, a glibc floor, a native `vst-ctl`, verified catalogs, a working phonemiser, a working speechd module, size and startup budgets, and more. Each one exists because the failure it catches is silent. [The release skill's packer reference](.claude/skills/release/references/linux-packer.md) explains them and gives their count.

**Windows.**

```powershell
.\build\build-polyg2p.ps1                   # builds x64 + x86 polyg2p.dll; needs Rust + MSVC
.\build\pack-zip.ps1 -Version <X.Y.Z>       # dist\VibeSuperTonic-<version>-win.zip (add -IncludeTestHarness for tools\)
```

## Under the hood

- **One platform-neutral core** (`VibeSuperTonic.Core`, zero NuGet packages, NativeAOT-clean) and shared ONNX runtime layer (`VibeSuperTonic.Onnx.Shared`, zero GPL/`espeak-ng`), with the text cleanup & offset-mapping pipeline, streaming DSP, model downloads, telemetry, and **3,405 Linux tests** across `Core` (2,352), `Ctl` (12), `Daemon` (630), `SpeechD` (167), and `Ui` (244), plus **141 Windows `Launcher.Tests`** (with `Core.Tests` also passing on Windows).
- **Linux:** `vibesupertonicd` owns the engines, LRU memory budget, and audio device. `vst-ctl` and `vst-speechd` are NativeAOT clients talking to the daemon over a Unix domain socket (with direct binary PCM framing for low-latency rendering and sub-millisecond `STOP` interrupts). `vibesupertonic-ui` is the Avalonia window. Piper's ONNX graph runs on the ONNX Runtime already in the box, checked for phoneme parity against Piper itself on every push (327 sentences, 8 languages, zero divergences).
- **Windows:** a pure-C# COM in-process server (`ISpTTSEngine`) registered through .NET ComHosting across both x64 and x86, with HKLM voice tokens written once and an HKCU CLSID that *Repair all* rewrites after the folder moves, without admin rights.
- Design notes: [MULTI-ENGINE-PLAN](docs/MULTI-ENGINE-PLAN.md), [REVAMP-PLAN](docs/REVAMP-PLAN.md), [LINUX-PORT-PLAN](docs/LINUX-PORT-PLAN.md), [PIPER-PLAN](docs/PIPER-PLAN.md), [SPEECHD-PLAN](docs/SPEECHD-PLAN.md), [STORE-SUBMISSION](docs/STORE-SUBMISSION.md), [RELEASING](docs/RELEASING.md), [TESTING-PLAN](docs/TESTING-PLAN.md), [WINDOWS-PLAN](docs/WINDOWS-PLAN.md).

## Roadmap

- [x] Windows SAPI 5 engine, Control Panel, DirectML, Sonic time-stretch, pronunciation dictionary
- [x] Linux: daemon, hotkeys, Reader window, tray icon *(0.2.8 tarball, 0.2.9 AppImage)*
- [x] Piper as a second engine *(0.2.11)* + pure-C# Phonikud Hebrew *(0.4.0)*
- [x] Speech Dispatcher module for Orca *(0.2.11)*
- [x] Snap on `stable`, with a store listing and screenshots *(0.2.17)*
- [x] Flatpak on Flathub *([flathub.org](https://flathub.org/apps/io.github.hananel_hazan.VibeSuperTonic), `flathub/flathub#10671` merged 2026-12-26)*
- [x] Orca speaking through the snap on Kubuntu *(0.2.17)*
- [x] Mixed-language routing, smart text cleanup, pitch shifting on Linux, MPRIS2 media controls, Shortcuts tab, chapter-split exports, and Wayland AutoCopy plain-text clipboard restore *(0.3.2)*
- [x] Five neural engines on Linux and Windows: Supertonic 3, Piper + Phonikud Hebrew, Kokoro 82M, Phonon 31M streaming, BlueTTS V3 + offline voice cloning; optional regex pronunciation rules; in-app update checking *(0.4.0)*
- [ ] AutoCopy inside the snap and the Flatpak
- [ ] A report from a daily screen-reader user
- [ ] Signed Windows binaries

## License

- **This repository's source code:** MIT. See [LICENSE](LICENSE).
- **The Linux packages (from 0.2.11 onward):** **GPL-3.0-or-later as a whole**, because they include `espeak-ng` (`LICENSE-PHONEMIZER.txt` inside each package has the terms and source offer). They also bundle the Apache-2.0 `polyg2p` FFI library (`LICENSE-POLYG2P.txt`), and the Snap and Flatpak include a minimal LGPL `ffmpeg` + LAME for export (`LICENSE-FFMPEG.txt`). The repository source itself stays MIT. Releases up to and including 0.2.10 contain no `espeak-ng` and are unaffected.
- **The Windows ZIP:** **MIT + Apache-2.0** (bundles Apache-2.0 `polyg2p.dll`; contains no `espeak-ng`, no GPL code, and no bundled model weights).
- **Downloaded voice models (never redistributed; SHA-256 verified after you accept each licence):**
  - **Supertonic 3:** [OpenRAIL-M](https://huggingface.co/Supertone/supertonic-3)
  - **Piper & Phonikud voices:** per-voice licences shown before download (most are CC0/permissive; 11 are non-commercial, including `he_IL-shaul-phonikud` under CC BY-NC 4.0); the Phonikud ONNX diacritizer is MIT
  - **Kokoro 82M:** Apache-2.0 (optional/CJK lexicons Apache-2.0 / MIT)
  - **Phonon 31M:** Apache-2.0
  - **BlueTTS V3:** MIT acoustic & voice-cloning ONNX graphs, BigScience OpenRAIL-M vocoder (fine-tuned from Supertonic 3), CC BY 4.0 built-in voices (LibriTTS-R), Apache-2.0 / BSD-2-Clause / MIT `polyg2p` data, and optional RenikudPlus Hebrew G2P (Apache-2.0 weights with CC BY 4.0 G2P attribution)
  - **ONNX Runtime / DirectML:** MIT (Microsoft)

## Credits

- [Supertone](https://supertone.ai/) for [Supertonic 3](https://github.com/supertone-inc/supertonic)
- [Rhasspy](https://github.com/rhasspy/piper) for Piper, and the voice contributors named in each voice's `MODEL_CARD`
- [Phonikud](https://huggingface.co/Phonikud/phonikud-onnx) for the pure-ONNX Hebrew diacritizer and Shaul Hebrew Piper voice
- [Kokoro 82M](https://huggingface.co/onnx-community/Kokoro-82M-v1.0-ONNX-timestamped) (`hexgrad` / `onnx-community`) and the `misaki` / pinyin / kanji lexicon authors
- [Phonon 31M](https://huggingface.co/onnx-community/phonon-31m-en-ONNX) (`gradium` / `onnx-community`) for streaming English synthesis and voices
- [BlueTTS V3](https://huggingface.co/notmax123/BlueV3-onnx), [RenikudPlus](https://huggingface.co/notmax123/RenikudPlus), and [polyg2p](https://github.com/maxmelichov/polyg2p) for multilingual synthesis, inline Hebrew/English G2P, and offline voice cloning
- [Sonic](https://github.com/waywardgeek/sonic) for pitch-preserving speech time-stretch and pitch shifting
- [espeak-ng](https://github.com/espeak-ng/espeak-ng), which turns text into the phonemes Piper voices were trained on
- The [Speech Dispatcher](https://freebsoft.org/speechd) project, whose module protocol puts these voices in front of Linux screen readers
- [Avalonia](https://avaloniaui.net/) for the cross-platform Linux desktop UI
- Microsoft for SAPI 5, ONNX Runtime and DirectML, and the .NET ComHosting team for making pure-C# COM servers possible
- Claude, for the pair-debugging, the commit messages, and not once complaining about seccomp
