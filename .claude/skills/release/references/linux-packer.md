# The Linux packer: what goes in the tree, what is asserted, and why

Read before changing `pack-tar.sh`, `pack-appimage.sh`, an assertion, the
espeak-ng payload, the Piper catalog, the Speech Dispatcher module or its
installer, the ONNX Runtime version or a GPU pack, and before installing a build
over a running one.

## The espeak-ng payload

**Since P5 (2026-08-27) a Linux release needs one step before any pack script**, because
the archive now contains a phonemiser:

```bash
bash build/build-espeak.sh          # ~2 min, and only when the payload is stale
```

It clones espeak-ng at the commit piper pins, builds it with audio and
time-stretch turned off, prunes 118 dictionaries to the ~31 the catalog and P1's
corpus need, and composes `build/espeak-out/espeak` — the payload `pack-tar.sh`
copies in. **The packer refuses to run without it** and refuses a payload whose
recorded pin disagrees with the script's, so a stale build cannot ship. It is a
separate script rather than a step inside the packer because it clones a
repository and compiles dictionaries: two minutes and a network fetch that have
nothing to do with a release run, and that only matter when the pin moves.

**From that release onward the archive as a whole is GPL-3.0-or-later**, because
it distributes espeak-ng. The repository's own source stays MIT — MIT is
GPL-compatible and no `.cs` file changes — and `LICENSE-PHONEMIZER.txt`, written
by the packer, is where the terms and the source offer live. Releases up to and
including 0.2.10 — the newest one published at that time — contain no espeak-ng
and are unaffected; that was worth saying in 0.2.11's notes, because "the project
became GPL" is what a reader will otherwise conclude retroactively.

## The Speech Dispatcher module

**Since S4 (2026-08-28) the archive also carries a Speech Dispatcher module** —
`vst-speechd` and `speechd-install.sh` beside `install.sh` — which is what makes
these voices reachable from Orca and anything else that speaks on Linux. The
installer is a shipped file in [build/](../../../../build/speechd-install.sh) rather than a
heredoc inside the packer, deliberately: it can be driven against a private
speech-dispatcher that way, and
[spike/speechd-s4-install/](../../../../spike/speechd-s4-install/README.md) is what does it.
**Never test it against your own `~/.config/speech-dispatcher`** — a mistake
there is somebody's screen reader going quiet, and the harness redirects
`XDG_CONFIG_HOME` precisely so it does not have to.

The installer's own safety rules (it undoes itself when a module goes missing) are
in [store-packages.md](store-packages.md), because `sandbox-setup.sh` reuses it
unchanged and an edit reaches the snap and the Flatpak too.

## `pack-tar.sh` and its assertions

Written 2026-08-22. `bash build/pack-tar.sh [-v X.Y.Z]`. It publishes all four
binaries into freshly emptied directories, composes the portable layout
(binaries at the root, `models/` and `data/` beside them — no `engine/` split,
because Linux has no COM bitness problem), writes `install.sh`, `uninstall.sh`,
`INSTALL.txt` and `LICENSE-MODELS.txt`, copies `models-manifest.json` and
`install-gpu.sh` to the root, and archives it.

**Twelve labelled assertion blocks** (1, 2, 3, 3b, 3c, 3d, 3e, 4, 4b, 4c, 5, 6; counted 2026-11-09 with `grep -c -E "^# --- [0-9]+[a-e]?\. |^# 4[bc]\. " build/pack-tar.sh`, which printed 12) run against the **composed tree** — this file owns the number. A few others repeat it, so change them with it: `git grep -n -i twelve -- build docs`, and the table in [TESTING-PLAN.md](../../../../docs/TESTING-PLAN.md). One of them, the budgets,
against the finished tarball as well — and each exists because the failure it
catches is silent:

- **All four binaries report the same version**, asked of the shipped files via
  `--version`. Guards a stale binary surviving in an output folder and a UI
  shipping that disagrees with its daemon.
- **The shipped `vst-ctl` is native, not a managed apphost.** `file` reports
  *byte-identical* output for both — verified — so the check is the absence of a
  companion `vst-ctl.dll` plus a size floor. A managed apphost is ~78 KB and
  works perfectly while costing ~100 ms on every hotkey press; the AOT binary is
  ~4 MB. A `grep ELF` check cannot tell them apart. CI checks the `.dll` too, but
  not the size floor — and it checks its own publish output, never the composed
  tree, which is the difference this assertion exists for.
- **No models in the archive.** They download on first run behind the
  OpenRAIL-M acceptance; shipping them would make that screen a lie.
- **No `libonnxruntime_providers_cuda.so` in the archive** (Phase 8b). It is
  330 MB against a 52 MB tarball and arrives by default with the GPU package the
  backend links; `Directory.Build.targets` removes it at publish. The first
  version of that removal lived in the backend csproj, looked correct and built
  clean — a target in a project governs *that project's* output, not the publish
  of the daemon referencing it — and this assertion is what caught the 330 MB.
- **`install-gpu.sh` fetches the same ONNX Runtime version the daemon links, and
  fetches it by hash.** The provider library and `libonnxruntime.so` are one
  build split across two files; a drift between them fails on the user's machine
  and nowhere else, and this is the only place both numbers are visible at once.
  Since 2026-08-30 the assertion also checks the **SHA-512 pin** — 128 hex
  characters, and pinned *for* the version being fetched, so a bump that forgets
  to re-pin fails the pack instead of failing every user's install after a 227 MB
  download. The pin is nuget.org's own published hash, re-derivable with one
  `curl`; the recipe is in the script above the constant. The CUDA/cuDNN wheels
  stay unpinned deliberately — `pip --require-hashes` is a maintenance surface
  whose failure mode lands on the user.
- **The glibc floor has not risen above 2.34** (Phase 9). Measured across every
  ELF in the tree: `vst-ctl` needs `GLIBC_2.34` and nothing else needs above
  2.27, because `vst-ctl` is the only binary compiled on the build machine — the
  runtime, Skia and ONNX Runtime all arrive prebuilt from NuGet. So the floor
  belongs to the toolchain rather than to this repository, it can rise under a
  distro upgrade with every test still green, and the symptom is a user on a
  supported distro told `GLIBC_2.39 not found` by a binary that ran yesterday.
  2.34 is Ubuntu 22.04+, Debian 12+, RHEL 9+.

- **The Piper voice catalog ships, and it is checked** (P4, 2026-08-25).
  `piper-voices.json` is copied to the archive root beside `models-manifest.json`
  — it is what the Voices tab reads, and without it an install can list the
  voices it has and offer none. Assertion 3b runs
  [check-piper-catalog.py](../../../../build/check-piper-catalog.py) over the shipped file
  and refuses an unhashed voice (it would download unverified, because an empty
  `sha256` means "nothing to check"), a non-https URL, a duplicate id, a filename
  that does not match its voice id, an entry with no licence text (the download
  gate would be empty), or a speaker count that disagrees with its names. It also
  refuses a catalog over 1 MB, which is the shape a generator bug that inlined
  weights would take — a stray `.onnx` is caught by assertion 3, and one enormous
  JSON file is not. Regenerate with
  `python3 build/gen-piper-catalog.py`; it is deterministic for a given revision
  and policy, and **it must stay that way** — a catalog that moves when
  regenerated is one whose per-voice `MODEL_CARD` review no longer describes what
  shipped.

- **The phonemiser is the one we built, and it works** (P5, 2026-08-27). Three
  failures, all silent, all in `espeak/`. *The revision*: nothing rebuilds the
  payload when the pin in [build-espeak.sh](../../../../build/build-espeak.sh) moves, so a
  months-old `espeak-out/` composes in without complaint — the packer compares
  the pin against the one the payload recorded. *The link line*: a build that
  picked up `libsonic` or `libpcaudio` because they were installed on the build
  machine produces an archive that works there and nowhere else, so the shipped
  `.so` must declare exactly `libc` and `libm`, and must export
  `espeak_TextToPhonemesWithTerminator` — which does not exist at the 1.52.0 tag
  and whose absence is wrong prosody rather than a failure. *The data*: *a
  missing dictionary makes espeak-ng exit 0, print one line to stderr that
  nothing reads, and return no phonemes* — which reaches a user as a voice they
  downloaded, accepted a licence for, installed and selected, and which then says
  nothing. So that check is behavioural: every espeak voice the catalog names
  phonemises a probe sentence against the **shipped** data, and exit code, stdout
  and stderr all have to be right. Nothing maps between the three names involved,
  because they disagree — `no_NO` is voice `nb` and reads `no_dict`, `es_MX` is
  `es-419` and reads `es_dict`. The catalog carries each voice's `espeakVoice`,
  taken from the model's own config, and `build-espeak.sh` discovers the
  dictionaries by asking espeak which file it failed to open.

- **The Speech Dispatcher module works, and its installer refuses a voiceless
  archive** (S4, 2026-08-28). Assertion 3e runs
  [check-speechd-payload.sh](../../../../build/check-speechd-payload.sh) over the composed
  tree. `vst-speechd` is the one binary nobody ever runs by hand: speechd spawns
  it, reads one line and **drops it on anything it does not like** — and a
  dropped module reaches the user as VibeSuperTonic simply missing from their
  screen reader's list, with no error on any screen they can reach. So the check
  is behavioural: the shipped binary must answer `INIT` with `299` *in the
  composed tree*, which is also the only way to prove `espeak/` landed where the
  module looks for it. Then the installer, which is the piece that can silence a
  machine: `--check` must pass and name the module in this tree, it must notice a
  config whose path does not exist (a moved install — trap 13), and a real
  install attempt must **refuse**, because the archive ships no voices and a
  synthesizer with nothing to say is worse than one that is absent. All hermetic
  — no speech-dispatcher, no display, no models — so it runs in CI's bare
  container too. Sabotage it with
  [payload-sabotage.sh](../../../../spike/speechd-s4-install/payload-sabotage.sh), which is
  possible *because* the assertion is a script rather than a step inside a
  four-minute pack.

- **The archive has a size budget, and so does `vst-ctl`'s startup** (S5,
  2026-08-30). Assertion 6 runs [check-budgets.sh](../../../../build/check-budgets.sh):
  75 MiB for the tarball against 60.7 measured, 18 MiB for `espeak/` against
  13.2, and a startup budget of this machine's own fork/exec floor plus 35 ms.
  The first two catch what assertions 3 and 4 cannot — those catch two *named*
  files, and most size regressions are a package reference that dragged in a
  native blob or a payload that quietly shipped `--full-data`. The third
  replaces a proxy: assertion 2 proves `vst-ctl` is *native*, which is not the
  same claim as *fast*, and a binary can stay native and acquire an ICU probe.
  **A tarball that fails is deleted**, because an artifact that exists is one
  somebody can ship. It is a separate script, like 3e, so that
  [budget-sabotage.sh](../../../../build/budget-sabotage.sh) can break each budget in a
  second instead of in a four-minute pack — which is how the 100 ms-slow-but-ELF
  case was actually observed being caught.

## The AppImage

**The AppImage's two new assertions are about one mechanism.** speech-dispatcher
execs a single absolute path with **no arguments** — measured: a binary field
containing a space fails with `Exec of module ... error 2` while speechd still
logs the module as loaded — so an AppImage install points it at a symlink,
`~/.local/bin/vst-speechd`, and AppRun's `$ARGV0` case turns that into the
module. Without that case the symlink falls through to AppRun's default branch
and **opens the window, once per utterance**. `pack-appimage.sh` therefore builds
such a symlink and asks it for both `--version` and `INIT`.

## The GPU packs and the ONNX Runtime version

**ONNX Runtime stays at 1.22.1 unless a newer package still ships win-x86.** 1.23.0
dropped it: the publish succeeds and every 32-bit SAPI host fails on first Speak. The
evidence is in
[the engine's project file](../../../../src/VibeSuperTonic.Engine/VibeSuperTonic.Engine.csproj).

**The WebGPU (Vulkan) pack is the vendor-neutral one, and its ORT is deliberately
NOT the managed binding's minor** (2026-10-03). `build/install-webgpu.sh` fetches
the `onnxruntime-webgpu` 1.27.0 wheel (Dawn linked statically; needs the system's
`libvulkan.so.1`, which the installer refuses to go without; tagged
`manylinux_2_27`, under the 2.34 floor) beside OpenVINO's shape: its own
`libonnxruntime.so`, loaded by `OrtProviders.UseRuntimeFrom`, lowest precedence
after CUDA and OpenVINO. It pairs a 1.27 runtime with the 1.22.1 binding —
measured, not assumed: AppendExecutionProvider "WebGPU", session creation and Run
all work against Mesa's software Vulkan, and "No supported adapters" is a clean
exception with none. So `check-webgpu-pack.sh` (assertion 4c) asserts native
**>=** managed and pins `MANAGED_VALIDATED`, instead of OpenVINO's same-minor
rule; bumping the binding means repeating that measurement. It also *runs* the
installer against stub `ldconfig` and `curl`. Sabotage:
`build/webgpu-pack-sabotage.sh`. Never run on a physical GPU yet.

**The optional GPU pack is not the packer's business.** `build/install-gpu.sh`
ships in the archive and fetches ~3.1 GB on request — the CUDA provider from
nuget.org, CUDA and cuDNN from PyPI — because a 52 MB download must not become a
3 GB one for a machine that may have no NVIDIA GPU. Never bundle it. If it
appears in the tree, assertion 4 is what will tell you.

## `install.sh` and a running daemon

`install.sh` **stops a running daemon before doing anything**, found by
`/proc/<pid>/exe` and never `pkill -f`, and `INSTALL.txt` says to do the same
before a hand-untar. `vibesupertonicd` is long-lived by design, Linux lets you
replace a running executable without complaint, and the result is a new binary
on disk with the old one still serving every hotkey press — and `status`
truthfully reporting the old version.
