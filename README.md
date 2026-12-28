<p align="center">
  <img src="build/vibesupertonic.png" alt="VibeSuperTonic icon" width="128">
</p>

<h1 align="center">VibeSuperTonic</h1>

<p align="center">
  <b>Text to speech for your desktop. Select text, press a key, and a natural neural voice reads it to you.</b><br>
  It runs entirely on your own computer, and it is also a voice your screen reader can use.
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
  <a href="#license"><img alt="License: MIT source, GPL-3.0-or-later packages" src="https://img.shields.io/badge/license-MIT%20%2F%20GPL--3.0%2B-blue"></a>
  <img alt="Category: Accessibility" src="https://img.shields.io/badge/category-Accessibility-8A2BE2">
  <a href="#calling-ai-riders-and-ai-agents"><img alt="AI riders and agents welcome" src="https://img.shields.io/badge/AI%20riders%20%26%20agents-welcome-ff69b4?logo=robotframework&logoColor=white"></a>
  <img alt="Works offline" src="https://img.shields.io/badge/cloud-none%2C%20runs%20offline-success">
  <a href="https://github.com/sponsors/Hananel-Hazan"><img alt="Sponsor on GitHub" src="https://img.shields.io/badge/sponsor-%E2%9D%A4-EA4AAA?logo=githubsponsors&logoColor=white"></a>
</p>

---

> **Heads up: this is my first vibe-coding project.** I've wanted a good neural voice on my desktop for a long, long time and never had a free weekend. Huge thanks to [Supertone](https://supertone.ai/) for [Supertonic](https://github.com/supertone-inc/supertonic) and to [Rhasspy](https://github.com/rhasspy/piper) for Piper. The actually-hard parts (the models) are theirs. And a shout-out to Claude Opus, who in roughly one day of pair-debugging turned "I want this" into a thing that ships, and who has since spent many more days finding out exactly how many ways a sandbox can say "Permission denied".
>
> **Work in progress, please be gentle.** It is missing a couple of things (listed [honestly below](#what-it-cant-do-yet)). It can also do a surprising number of other things, which is most of the rest of this page.

## What is it?

**VibeSuperTonic is a text-to-speech app.** You select text anywhere, in a browser, a PDF, an email or a terminal, and press **Ctrl+`**. It reads the text aloud in a natural-sounding neural voice and highlights each word in a small window as it goes. **Ctrl+~** makes it stop, which you'll want at some point.

<p align="center">
  <img src="docs/screenshots/reading.gif" alt="The Reader window highlighting each word as VibeSuperTonic reads it aloud" width="900">
</p>

Everything happens on your machine. There is no account, no cloud, no API key and no subscription, and the words you read are never sent anywhere.

It is two things at once:

- **A reader for sighted people who would rather listen**, for long articles, proofreading your own writing, tired eyes, dyslexia, or learning a language.
- **A voice for people who cannot see the screen.** It installs as a [Speech Dispatcher](https://freebsoft.org/speechd) module, so the same voices are available to **Orca** and to anything else on Linux that speaks.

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

GitHub opens each file on its own page; press **View raw** there to play it. For the 65 Piper voices, Rhasspy keeps a [sample page for every one of them](https://rhasspy.github.io/piper-samples/).

<table>
  <tr>
    <td><img src="docs/screenshots/reader.png" alt="Reader tab: the text being read, with the current word highlighted"></td>
    <td><img src="docs/screenshots/voices.png" alt="Voices tab: 65 downloadable Piper voices, each with its size and licence"></td>
    <td><img src="docs/screenshots/tune.png" alt="Tune tab: engine, voice, language, speed and quality settings"></td>
  </tr>
  <tr>
    <td align="center"><b>Reader</b>: follow along, click a word to jump there</td>
    <td align="center"><b>Voices</b>: 65 more, licence shown before download</td>
    <td align="center"><b>Tune</b>: for all voices, one engine, or one voice</td>
  </tr>
</table>

## What it can do

It can do more than you'd expect from something that started as a weekend project and then took over a lot of weekends.

- 🗣️ **Five offline neural engines, 300+ downloadable voices.** **Supertonic 3** (10 voice styles, 31 languages), **Piper + Phonikud** (66 voices across 36 languages, including pure-C# Hebrew), **Kokoro 82M** (54 voices across 8 languages with exact per-word timing, Apache-2.0), **Phonon 31M** (166 ultra-low-latency streaming English voices, Apache-2.0), and **BlueTTS V3** (15 multilingual voices with inline Hebrew/English and offline voice cloning, MIT + Apache-2.0). Supertonic is optional — every download is pinned by SHA-256 and shows its licence first.
- ⌨️ **Global hotkeys.** ``Ctrl+` `` reads whatever is selected and interrupts anything already playing, `Ctrl+~` stops, and six `Ctrl+Alt` keys pause/resume (``Ctrl+Alt+` ``), change speed (`Ctrl+Alt+=` / `Ctrl+Alt+-`), jump by sentence (`Ctrl+Alt+PgDn` / `Ctrl+Alt+PgUp`), and read the clipboard (`Ctrl+Alt+~`).
- 👀 **A Reader window** that highlights each word as it's spoken. Click any word to jump there.
- 🦮 **A Speech Dispatcher module**, so Orca and other speechd clients can use these voices. It refuses to register while no voice is installed, and it **puts every other synthesizer back**. Adding one module the naive way removes all the others, and a blind user's desktop going quiet is the worst bug this project can ship.
- ⚡ **Keystroke echo stays on espeak-ng.** We measured a single letter at 383 ms with the neural voice and 4 ms with espeak-ng. So typing echo goes to the fast voice and reading goes to the nice one. That's a decision made from a measurement, not something nobody noticed.
- 🎛️ **Tuning:** speed up to 2× without the chipmunk effect (pitch-preserving Sonic time-stretch), pitch shift (−6 to +6 semitones), quality presets, model precision (INT8/FP32), and volume trim. Settings can apply to all voices, to one engine, or to a single voice.
- 📖 **A pronunciation dictionary.** Teach it that "Tcl" is "tickle", that "kg" is "kilograms", and how to say your colleague's name.
- 🧮 **It measures your machine** once and picks a thread count and CPU or GPU from the result, instead of guessing.
- 🎮 **Optional GPU acceleration** (CUDA, Intel OpenVINO, and Vulkan/WebGPU on Linux; DirectML on Windows). If the GPU isn't available it falls back to the CPU on its own.
- 🖥️ **A command-line client**, `vst-ctl`: speak, stop, pause/resume, adjust rate, seek by sentence, read the clipboard, render to WAV, MP3, AAC (`.m4a`), or FLAC, install/remove voices, inspect diagnostics/config, and benchmark. It's scriptable, and good for cron jobs that should announce themselves.
- 🔒 **Private by design.** Nothing leaves your computer except the one-time voice download from Hugging Face, which happens after you accept the voice's licence.
- 🪟 **Windows too.** A SAPI 5 engine that shows up in NVDA, Narrator, Balabolka and every other SAPI program. [Details below](#windows).

## What it can't do (yet)

These are the missing things, stated plainly so you don't find them the hard way:

- 🚫 **GNOME on Wayland can't read your selection with the hotkey.** That's stock Ubuntu's default desktop. Reading the selection needs the `ext-data-control` protocol, and GNOME declines to implement it for security reasons. The window, the screen-reader voice and `vst-ctl speak` all still work there. X11 works, and so does Wayland on KDE Plasma (Kubuntu).
- 🐢 **The first sentence is slow.** The model has to load into memory first, so expect 2 to 5 seconds of "did it crash?" silence on a CPU. After that, sentences start in well under a second.
- 🧷 **In the snap and the Flatpak, the hotkeys and the screen reader take one terminal command.** A sandbox isn't allowed to change your desktop's shortcuts or Speech Dispatcher's configuration, and we'd rather ask you than ask the store for scary permissions. See [the commands](#snap-ubuntu-app-center-and-kubuntu-discover).
- 🔁 **On KDE you need to log out and back in** once after binding the hotkeys, because KDE reads new shortcuts only at login.
- 📦 **After a snap update, the screen-reader voice keeps running the old version until you next log in.** Speech Dispatcher never restarts a voice module, so we can't swap it underneath you. Updates wait until you choose **Update now** in the notification or tray menu (or until snapd applies them within 14 days).
- 🎵 **No SSML phoneme tags yet.** Pitch shifting (−6 to +6 semitones) works on both Linux and Windows, while `<phoneme>` tags are not yet parsed; use the Pronunciations tab for custom words.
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

Log out and back in on KDE. The first time you open the app it offers to download the voices. Models and settings live in `~/snap/vibesupertonic/common` and survive updates.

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

Log out and back in on KDE. Models and settings live in `~/.var/app/io.github.hananel_hazan.VibeSuperTonic/data` and survive updates. A standalone `.flatpak` bundle is also on the [Releases page](https://github.com/Hananel-Hazan/VibeSuperTonic/releases/latest).

### AppImage

One file, no installation and no sandbox. Download `VibeSuperTonic-<version>-x86_64.AppImage` from [Releases](https://github.com/Hananel-Hazan/VibeSuperTonic/releases), then:

```bash
chmod +x VibeSuperTonic-*-x86_64.AppImage
./VibeSuperTonic-*-x86_64.AppImage                    # opens the window
./VibeSuperTonic-*-x86_64.AppImage bind               # the hotkeys
./VibeSuperTonic-*-x86_64.AppImage speechd-install    # optional: the screen reader voice
./VibeSuperTonic-*-x86_64.AppImage store              # where your voices and settings are
```

Out of the box, voices and settings go in a `VibeSuperTonic/` folder right beside the file.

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

- **Why the fixed name:** the runtime finds `.home` by the file's *exact* name. Keep the version number in it, and the next version's file starts with a new, empty home. To upgrade, stop it (`./VibeSuperTonic.AppImage ctl shutdown`) and replace the file, keeping the name.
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

- x86_64, glibc 2.34 or newer: Ubuntu 22.04+, Kubuntu 22.04+, Debian 12+, Fedora 35+, RHEL 9+
- PulseAudio or PipeWire
- X11, or Wayland on KDE Plasma or a wlroots compositor (see [the GNOME note](#what-it-cant-do-yet))
- About 1 GB of disk and 1 GB of RAM for Supertonic. A Piper voice is about 60 MB.
- **Nothing to preinstall.** No .NET, no Python and no espeak. Every release is started in CI inside a bare `ubuntu:22.04` container with no display, no audio device and no models, so "it runs on a supported distro" is something we test rather than something we claim.

## Using it

| | |
| --- | --- |
| **Ctrl+`** | read the selection, interrupting whatever is playing (on KDE with a Hebrew layout the same key is **Ctrl+;**, and that is bound too) |
| **Ctrl+~** | stop |
| **Ctrl+Alt+`** | pause or resume (KDE Hebrew alternate **Ctrl+Alt+;**) |
| **Ctrl+Alt+=** / **Ctrl+Alt+-** | 10% faster / 10% slower |
| **Ctrl+Alt+PgDn** / **Ctrl+Alt+PgUp** | next / previous sentence |
| **Ctrl+Alt+~** | read the clipboard |
| Tray icon | open the window, read the selection, pause or resume reading, or apply a pending snap update |
| `vst-ctl speak "text"` | say something from a script |
| `vst-ctl pausetoggle` / `rate +1\|-1\|reset` / `seek --sentence +1\|-1` | control active playback |
| `vst-ctl read --clipboard` | read the clipboard directly |
| `vst-ctl render --voice F1 --out hi.wav "text"` | render speech to WAV, MP3, AAC (`.m4a`), or FLAC (`--out` or stdout for WAV) |
| `vst-ctl voices` | list installed voices and the 65 you could download |
| `vst-ctl voice install en_US-lessac-medium --accept-licence` / `voice remove <id>` | install or remove a Piper voice |
| `vst-ctl diagnostics` / `config` | inspect runtime diagnostics and active configuration |
| `spd-say -o vibesupertonic "hello"` | test the screen reader module |

In the snap the client is called `vibesupertonic.ctl`.

The Linux window has seven tabs: **Reader**, **Voices**, **Tune**, **Pronunciations**, **Export**, **Status** and **About**. The Voices tab shows each Piper voice's licence *before* anything downloads, because ten of the Piper voices are licensed for non-commercial use only.

## Calling AI riders and AI agents

**This is an accessibility tool, and it needs more hands, including hands that type through an AI.**

It was built by one human and one AI, and it shows in the best way: every fix in the history came with a reason, and every check was deliberately broken once to prove it can fail. If you're an **AI rider** (a human who builds with Claude, Copilot, Cursor, Codex, Aider or whatever you ride), or an **AI agent** working for one, this project is a good place to point your model.

**Where to start.** These are real, open, and useful to real people:

- 🦮 **Use it with Orca for a day** and tell us what a screen-reader user notices. It works on Kubuntu, but only a daily user finds the things that matter. This is the most valuable contribution there is, and it needs a human ear. An agent can prepare the test plan.
- 🐧 **The Flatpak on KDE/Wayland:** window opening, tray icon, export, and Wayland selection source were verified in 0.2.18; pressing the Flatpak hotkey on Plasma/Wayland, the tray icon after logout/login, and Orca through the Flatpak module still need desktop testing.
- 🔁 **Move the screen-reader voice to a new snap version without a logout.** speech-dispatcher 0.12 never restarts a module that exits (we measured it), so this probably means a change in speech-dispatcher itself. That would be a good upstream contribution.
- 🖥️ **Handle a stale `XAUTHORITY` on X11** for a daemon that outlived a logout. The window and X11 selection capture both already follow the latest client's `XAUTHORITY` (`NativeXAuthority`, applied in `DaemonServer.CaptureSelection`). What remains open: other X11 paths (for example the AutoCopy key press and the clipboard fallback) are not re-checked, and none of it has been tried across a real logout. Verify before closing.
- 🎵 **Pitch shifting on Linux**, separate from time-stretch (Windows SAPI already supports `<pitch>` via Sonic pitch shifting).
- 🪟 **The Windows catch-up list** in [docs/WINDOWS-PLAN.md](docs/WINDOWS-PLAN.md).
- 🌍 **Pronunciation dictionaries** for more languages.

**House rules, for humans and models alike:**

1. **Read [CLAUDE.md](CLAUDE.md) first.** It's the project's short brief for AI agents, and it works for any model, not only Claude. How releases are built, and why each check exists, is in the [release skill](.claude/skills/release/SKILL.md), which is plain Markdown that any agent or human can read. Then read [docs/TESTING-PLAN.md](docs/TESTING-PLAN.md) before adding a test.
2. **A check that has never been seen failing is not evidence.** When you add an assertion, break the thing it guards once and watch it catch the break. Then say so in the PR.
3. **Silence is the worst bug.** For a blind user, a voice that quietly says nothing is worse than a crash with an error message. Treat anything that can fail silently as severe.
4. **Never test Speech Dispatcher changes against your own `~/.config/speech-dispatcher`.** Use the harness in [spike/speechd-s4-install/](spike/speechd-s4-install/README.md), which redirects `XDG_CONFIG_HOME` precisely so that a mistake doesn't turn somebody's screen reader off.
5. **Ship with the packaging scripts, not with a bare `dotnet publish`.** The scripts in [build/](build/) are what make an artifact installable.
6. **Say in your PR that an AI helped.** It isn't a confession, it's useful context: it tells a reviewer to check the claims rather than the typing. Commit trailers like `Co-Authored-By:` are welcome.
7. **Keep the dependencies few.** The engine depends on Supertonic and ONNX Runtime. The Linux window adds Avalonia and nothing else, and the daemon has to start on a machine with no display at all.

Agents: the design notes, the handoffs and the reasoning behind every decision are in [docs/](docs/). A human reviews everything before it merges, so be bold in the branch and honest in the description.

## Support the project

VibeSuperTonic is free, and it will stay free. If it reads to you every day and you'd like to say thanks, you can [sponsor it on GitHub](https://github.com/sponsors/Hananel-Hazan). A bug report, a pull request, or a report from a screen-reader user is worth just as much.

## Building from source

**Linux.** You need the .NET 10 SDK. The packers publish, compose, check and archive in one go:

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

The tarball packer runs a set of assertions against what it built: matching versions, no bundled models, a glibc floor, a native `vst-ctl`, a working phonemiser, a working speechd module, size and startup budgets, and more. Each one exists because the failure it catches is silent. [The release skill's packer reference](.claude/skills/release/references/linux-packer.md) explains them and gives their count.

**Windows.**

```powershell
.\build\build-polyg2p.ps1                   # builds x64 + x86 polyg2p.dll; needs Rust + MSVC
.\build\pack-zip.ps1 -Version <X.Y.Z>       # dist\VibeSuperTonic-<version>-win.zip
```

## Windows

The project started here: a **portable SAPI 5 engine** that shows up in any SAPI 5 client, including Balabolka, NVDA, Microsoft Narrator, System.Speech, Edge Read Aloud and Lingoes. It supports all five pure-MIT/Apache-2.0/OpenRAIL-M engines (Supertonic 3, Phonikud Hebrew, Kokoro 82M, Phonon 31M streaming, and BlueTTS V3) with full SAPI events (word and sentence boundaries, exact Kokoro timings, bookmarks, SSML `<prosody rate>` and `<pitch>`, sentence skip), plus a Control Panel with Status, Voices, Tune, Pronunciations, Export, Benchmark, Monitor, Advanced and About tabs.

**Install:** download `VibeSuperTonic-<version>-win.zip` from [Releases](https://github.com/Hananel-Hazan/VibeSuperTonic/releases), extract it anywhere, run `VibeSuperTonic.exe`, install any voice(s) on the **Voices** tab (Supertonic is optional), or press **Repair all** on the **Status** tab. That's one UAC prompt to register your installed voices with accurate Windows language tags. After that the folder is fully portable.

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

**Other Windows notes.** GPU acceleration uses DirectML and is on by default. To choose between an integrated and a dedicated GPU, go to *Settings → System → Display → Graphics*. The ZIP includes `tools\VibeSuperTonic.TestHarness.exe`, which drives the engine through a real SAPI client and checks that word-boundary offsets land on the right characters. Attach its output if you report highlight drift. To uninstall, use *Advanced → Danger zone → Unregister*, then delete the folder.

## Under the hood

- **One platform-neutral core** (`VibeSuperTonic.Core`) and shared ONNX runtime layer (`VibeSuperTonic.Onnx.Shared`), with the text pipeline, streaming DSP, model download, telemetry, and 3,004 Linux tests across `Core`, `Daemon`, `SpeechD`, and `Ui`.
- **Linux:** `vibesupertonicd` owns the model and the audio device. `vst-ctl` is a NativeAOT client, so a hotkey press doesn't pay for starting .NET. `vibesupertonic-ui` is the Avalonia window. `vst-speechd` is the Speech Dispatcher module. Piper's ONNX graph runs on the ONNX Runtime already in the box, and it's checked for phoneme parity against Piper itself on every push (327 sentences, 8 languages, zero divergences).
- **Windows:** a pure-C# COM in-process server (`ISpTTSEngine`) registered through .NET ComHosting, with an HKLM voice token written once and an HKCU CLSID that *Repair all* rewrites after the folder moves, without admin rights.
- Design notes: [LINUX-PORT-PLAN](docs/LINUX-PORT-PLAN.md), [PIPER-PLAN](docs/PIPER-PLAN.md), [SPEECHD-PLAN](docs/SPEECHD-PLAN.md), [STORE-SUBMISSION](docs/STORE-SUBMISSION.md), [RELEASING](docs/RELEASING.md), [WINDOWS-PLAN](docs/WINDOWS-PLAN.md).

## Roadmap

- [x] Windows SAPI 5 engine, Control Panel, DirectML, Sonic time-stretch, pronunciation dictionary
- [x] Linux: daemon, hotkeys, Reader window, tray icon *(0.2.8 tarball, 0.2.9 AppImage)*
- [x] Piper as a second engine: 65 voices, 35 languages *(0.2.11)*
- [x] Speech Dispatcher module for Orca *(0.2.11)*
- [x] Snap, working under strict confinement on Kubuntu *(0.2.17)*
- [x] Snap on `stable`, with a store listing and screenshots *(0.2.17)*
- [x] Flatpak on Flathub *([flathub.org](https://flathub.org/apps/io.github.hananel_hazan.VibeSuperTonic), `flathub/flathub#10671` merged 2026-12-26)*
- [x] Orca speaking through the snap on Kubuntu *(0.2.17)*
- [x] The read key stops a reading of the same selection *(0.2.19)*
- [x] Programs that publish no highlight: a clipboard switch, and opt-in AutoCopy through the RemoteDesktop portal, Wayland only *(0.2.19)*
- [ ] AutoCopy inside the snap and the Flatpak, and restoring the clipboard afterwards
- [ ] A report from a daily screen-reader user
- [x] Pitch shifting on Linux *(0.3.2)*
- [x] Five neural engines on Linux and Windows: Supertonic 3, Piper + Phonikud Hebrew, Kokoro 82M, Phonon 31M streaming, BlueTTS V3 + offline voice cloning *(0.4.0)*
- [ ] Signed Windows binaries
- [x] Windows: 31 Supertonic languages *(the remaining Windows catch-up items are in [WINDOWS-PLAN](docs/WINDOWS-PLAN.md))*

## License

- **This repository's source code:** MIT. See [LICENSE](LICENSE).
- **The Linux packages, from 0.2.11 onward: GPL-3.0-or-later as a whole**, because they include espeak-ng, the phonemiser the Piper voices need. `LICENSE-PHONEMIZER.txt` inside each package has the terms and the offer of source. The source itself stays MIT. Releases up to and including 0.2.10, and the Windows ZIP, contain no espeak-ng and are not affected.
- **Supertonic models:** [OpenRAIL-M](https://huggingface.co/Supertone/supertonic-3). They're never redistributed; they download on first run, after you accept the licence.
- **Piper voices:** each has its own licence, shown before download. Some are non-commercial.
- **ONNX Runtime / DirectML:** MIT (Microsoft).

## Credits

- [Supertone](https://supertone.ai/) for the [Supertonic](https://github.com/supertone-inc/supertonic) neural TTS model
- [Rhasspy](https://github.com/rhasspy/piper) for Piper, and the voice contributors named in each voice's `MODEL_CARD`
- [espeak-ng](https://github.com/espeak-ng/espeak-ng), which turns text into the phonemes a Piper voice was trained on
- The [Speech Dispatcher](https://freebsoft.org/speechd) project, whose module protocol puts these voices in front of a screen reader
- Microsoft for SAPI 5, ONNX Runtime and DirectML, and the .NET ComHosting team for making pure-C# COM servers possible
- Claude, for the pair-debugging, the commit messages, and not once complaining about seccomp
