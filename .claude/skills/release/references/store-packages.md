# The store packages (snap and Flatpak): what they assert, and why

Read before touching the snap, the Flatpak, `sandbox-setup.sh`, the bundled
ffmpeg, `speechd-install.sh`, a `PackageReference`, or code that finds the data
folder, the control socket, the daemon, the window or ffmpeg inside a sandbox.
Submission steps and where each store stands are
in [STORE-SUBMISSION.md](../../../../docs/STORE-SUBMISSION.md).

Written 2026-09-25. Both sandboxes make the program's directory read-only, so
three things in the code changed, each of which was silent when wrong:
`LinuxDataPaths.DetectSandbox` moves the store to `$SNAP_USER_COMMON` or the
Flatpak's `~/.var/app/<id>/data`; the install check records
`/snap/<name>/current` and `$SNAP_REAL_HOME`, because snapd renames both the
program's directory and `$HOME` on every refresh and the "program moved" banner
would otherwise greet every snap user after every update; and in a Flatpak the
socket moves to `$XDG_RUNTIME_DIR/app/<id>/` (every `flatpak run` has a private
`/run/user/<uid>`) and the daemon is started through `flatpak-spawn` so it
outlives its sandbox (`FlatpakPeer`, `DaemonLaunch` in Core).

**The hotkeys and the Speech Dispatcher module are set up from the host**, by
[sandbox-setup.sh](../../../../build/sandbox-setup.sh), which ships in both. That is a
decision: it keeps the snap free of `personal-files` and classic confinement and
the Flatpak free of home access, all of which need a manual store review. **Do
not add those grants to make binding work from inside.** It reuses
`keybindings.sh` and `speechd-install.sh` unchanged. Its own harness is
[check-sandbox-setup.sh](../../../../build/check-sandbox-setup.sh), with negative controls,
in CI's `linux` job.

**In a snap the control socket is abstract, `@snap.<instance>.ctl-<uid>`, not a
file** (`SnapPeer` in Core), and **every app that can start the daemon plugs
`network-bind`**. snapd's default seccomp filter has `bind()` but not `listen()`,
which only `network-bind` grants, whatever the address; so revision 1 on the
store's edge channel aborted its daemon 1.7 s after every hotkey press, while
every packer check passed: they all ran the snap's files outside confinement. It
was first blamed on AppArmor, and the abstract socket was that wrong guess; the
kernel's `type=1326 ... syscall=50` line is what named seccomp. An abstract
socket has no file mode, so the daemon checks each peer's uid (`SO_PEERCRED`,
`PeerCredentials`) and refuses other users. **`pack-snap.sh --test-install`**
installs the snap under snapd and makes its daemon answer; CI's snap job runs it,
and it was seen failing on the unfixed code before the fix went in. It also runs
[check-snap-speechd.sh](../../../../build/check-snap-speechd.sh): a **private**
speech-dispatcher, started once from a shell and once socket-activated through
`systemd-run --user` as a desktop starts it, must load the snap's module and keep
everything it offered before. A desktop with the snap installed can run the same
script; it never touches the user's own speech-dispatcher. And it opens the
window **the way the tray does**: `vibesupertonicd --window-command` (the daemon's
own rule, `SnapWindow` in Core, which reads the window app's command chain from
`meta/snap.yaml`) run inside `ctl`'s confinement on Xvfb must stay up, and the
bare `$SNAP/vibesupertonic-ui` in the same place must not, or the check cannot
tell them apart. Revision 3's window aborted on every tray click
(`libfontconfig.so.1` missing) because the daemon ran the bare binary.

**`speechd-install.sh` undoes itself** when a module that was offered before the
install is missing after it: it restores the previous config, restarts
speech-dispatcher, confirms the old modules answer, and exits non-zero. Until
2026-09-25 it printed one warning line above "Done", and on the first snap install
that left a hung speech-dispatcher for the user to find. It also SIGKILLs a
speech-dispatcher that has not exited 5 s after SIGTERM: a socket-activated one
that is still dying keeps its service active, so systemd starts no new one and
every client queues forever.

`pack-snap.sh` asserts, on the finished snap: the version; **strict**
confinement; all five apps (`vibesupertonic`, `daemon`, `ctl`, `speechd`,
`setup`); `network-bind` (the control socket) and `unity7` (the tray's session
bus) on the four that can start the daemon, and **every plug of the window app on
`daemon`, `ctl` and `speechd` too**, because the daemon opens the window from the
tray and a process runs under its starter's confinement; `PULSE_SERVER` pointing
at `/run/user/$SNAP_UID/pulse/native` for every app, because inside a snap
`XDG_RUNTIME_DIR` is private and a daemon started by the bare `ctl` otherwise
finds no sound server;
**no `command-chain` on `ctl`**, because an extension there wraps
every hotkey press in a launcher script and nothing else would ever complain; no
models and no CUDA provider; the daemon's three staged libraries (PulseAudio,
X11, Wayland); and the module answering `INIT` with 299. `--check <file.snap>`
runs only these, which is how all seven were seen failing. `pack-flatpak.sh
--test-install` installs the bundle and asserts the store lands under
`~/.var/app`, the module answers `INIT` inside the sandbox, and the host-side
`vst-ctl`, run from the deployment's `active` path as a hotkey runs it, looks for
the daemon in the shared runtime directory. If that were wrong, every press
would start a second daemon nobody talks to.

**Flathub gets a second manifest, built from source** (2026-09-27), because it
refuses one that installs a prebuilt archive:
[the .source.yml.in](../../../../build/flatpak/io.github.hananel_hazan.VibeSuperTonic.source.yml.in),
with the `dotnet10` SDK extension, the NuGet packages pinned in
[nuget-sources.json](../../../../build/flatpak/nuget-sources.json), espeak-ng at
`build-espeak.sh`'s pin (and libsonic, which espeak-ng's CMake otherwise clones
at configure time even though nothing links it: `build-espeak.sh --sonic-src`
refuses any commit but the one espeak-ng names), and **`pack-tar.sh` run inside the build**, so it is
still the one packer and its assertions still run. `pack-flatpak.sh
--from-source` builds it and `--flathub TAG` writes the submission. The package
list must be the one **the SDK's own dotnet** restores (runtime packs follow the
SDK's version, not ours): regenerate it with
`python3 build/flatpak/gen-nuget-sources.py --in-sdk 26.08`, and CI's
[flathub workflow](../../../../.github/workflows/flathub.yml) refuses a stale one. When a
`PackageReference` changes, that file changes with it.

**The snap and the Flatpak carry a minimal ffmpeg for export; the tarball and
the AppImage never do** (2026-10-03). A sandbox cannot see the host's ffmpeg, so
MP3/AAC/FLAC were unavailable there. [build-ffmpeg.sh](../../../../build/build-ffmpeg.sh) is
the one recipe for the snap's `ffmpeg` part and both Flatpak manifests: ffmpeg
pinned by commit, LAME by SHA-256 (the pins live in the script; the manifests'
copies are compared by [check-ffmpeg-pins.sh](../../../../build/check-ffmpeg-pins.sh)),
LGPL only (no `--enable-gpl`/`--enable-nonfree`, so native `aac`, no fdk),
`--disable-everything` plus exactly what `FfmpegTools.BuildArgs` uses, 1.9 MB. It
lands at `$SNAP/ffmpeg/ffmpeg` and `/app/lib/vibesupertonic/ffmpeg/ffmpeg` with
`LICENSE-FFMPEG.txt` (the source offer) beside it; `FfmpegDetector` looks there
first inside a sandbox (`VST_FFMPEG`, bundled, `PATH`).
[check-ffmpeg-bundle.sh](../../../../build/check-ffmpeg-bundle.sh) encodes a piped WAV with
BuildArgs's exact arguments (ExportTests compares its copy, so **a new ffmpeg
option in BuildArgs fails a unit test until the check, and maybe the recipe,
follow**); the packers run it on the package and inside confinement, and
`vst-ctl --export-formats` there must name the bundled one. Sabotage:
[ffmpeg-bundle-sabotage.sh](../../../../build/ffmpeg-bundle-sabotage.sh), in CI's `linux`
job. `check-composed-tree.sh` refuses an ffmpeg in the tarball's tree.
`ExportRunner` falls back to a private temp file plus a copy when the target's
folder refuses a sibling (the Flatpak document portal).
