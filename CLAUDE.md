# VibeSuperTonic: rules for every chat

A free, offline neural text-to-speech reader. One repository ships two products under one version number:

- **Windows:** a portable SAPI 5 engine (x64 and x86) and its Control Panel.
- **Linux:** a daemon (`vibesupertonicd`), a hotkey client (`vst-ctl`), a window (`vibesupertonic-ui`) and a Speech Dispatcher module (`vst-speechd`) that brings the voices to Orca.

The source is MIT. The voice models are never shipped: they download on first run, after the user accepts their licence.

**Load the `release` skill ([.claude/skills/release/SKILL.md](.claude/skills/release/SKILL.md)) before you build, pack, ship, release, version or tag anything, and before you edit `build/`, `.github/workflows/`, a `PackageReference`, the ONNX Runtime or espeak-ng pin, `piper-voices.json`, `FfmpegTools.BuildArgs`, the Speech Dispatcher module, or code that finds the data folder, the control socket, the daemon, the window or ffmpeg inside a snap or Flatpak.**

## Rules

- **Only the packing scripts in `build/` make something shippable.** Never hand a user the output of a bare `dotnet build` or `dotnet publish`, or a hand-rolled archive. If a script is broken, fix the script.
- **The version is the user's decision.** Ask; never pick one silently. `<VstVersion>` names the version being built, not the last one shipped.
- **Pack, verify and tag in one sitting.** The user pushes tags.
- **A check that has never been seen failing is not evidence.** Break what it guards once, when you write it. Read [docs/TESTING-PLAN.md](docs/TESTING-PLAN.md) before you add a test.
- **Never put an early-exiting consumer in a shell pipeline** in a check or packing script (`head`, `grep -q`, `awk '{...; exit}'`). It closes the pipe, the producer dies of SIGPIPE, and under `pipefail` the script ends with no message or reports a match as missing. Use a glob, a file, `grep -c`, or an awk that reads to the end.
- **Never test Speech Dispatcher work against your own `~/.config/speech-dispatcher`.** A mistake there silences somebody's screen reader. Use the harness in [spike/speechd-s4-install/](spike/speechd-s4-install/README.md).
- **Never widen the store sandboxes** to make hotkeys or the screen reader bind from inside: no `personal-files`, no classic confinement, no home access. [build/sandbox-setup.sh](build/sandbox-setup.sh) does it from the host.
- **Run the Linux tests in one process:** `dotnet test VibeSuperTonic.linux.slnx -m:1`. Parallel runs crash and look like product bugs.
