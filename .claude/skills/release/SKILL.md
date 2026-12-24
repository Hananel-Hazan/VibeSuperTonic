---
name: release
description: Build, pack, ship, release, version or tag VibeSuperTonic. Use whenever the user asks for a build, an executable to test, an archive to hand off, a ZIP, tarball, AppImage, snap or Flatpak, a release, a version bump or a tag, or asks what a version contained or whether it shipped. Also use before editing build/, .github/workflows/, a packaging check, a PackageReference, the ONNX Runtime or espeak-ng pin, piper-voices.json, FfmpegTools.BuildArgs, the Speech Dispatcher module, or src/ code that behaves differently inside a snap or Flatpak, because packaging files must change with them, and before installing a build over a running one. Holds the packing scripts, the version and tag rules, what each packer asserts and why, the store sandbox rules and what CI checks.
---

# Build, pack, version, tag

For a build, a release, an executable to test, an archive to hand off, or changes
to ship to the user, use the packing script **for the platform they mean**. Ask
which one if it is not obvious: one repository ships two products. Run every
command from the repository root.

| Target | Script | Output |
| --- | --- | --- |
| Windows | [build/pack-zip.ps1](../../../build/pack-zip.ps1) | `dist/VibeSuperTonic-<version>-win.zip` |
| Linux | [build/pack-tar.sh](../../../build/pack-tar.sh) | `dist/VibeSuperTonic-<version>-linux-x64.tar.gz` |
| Linux, AppImage | [build/pack-appimage.sh](../../../build/pack-appimage.sh) | `dist/VibeSuperTonic-<version>-x86_64.AppImage` |
| Linux, snap | [build/pack-snap.sh](../../../build/pack-snap.sh) | `dist/VibeSuperTonic-<version>-amd64.snap` |
| Linux, Flatpak | [build/pack-flatpak.sh](../../../build/pack-flatpak.sh) | `dist/VibeSuperTonic-<version>-x86_64.flatpak` |

## Read the part you need

| Before you | Read |
| --- | --- |
| prepare any release (release notes, store metadata), verify what you packed, or publish it | [docs/RELEASING.md](../../../docs/RELEASING.md), and [docs/STORE-SUBMISSION.md](../../../docs/STORE-SUBMISSION.md) for the stores |
| change `pack-tar.sh`, `pack-appimage.sh`, an assertion, the espeak-ng payload, the Piper catalog (`piper-voices.json`), the Speech Dispatcher module or a GPU pack; or install or unpack a build over a running one | [references/linux-packer.md](references/linux-packer.md) |
| touch the snap, the Flatpak, `sandbox-setup.sh`, the bundled ffmpeg, a `PackageReference`, or code that finds the data folder, the control socket, the daemon, the window or ffmpeg inside a sandbox | [references/store-packages.md](references/store-packages.md) |
| change the ONNX Runtime version, or `speechd-install.sh` | both of the above |
| add or change a test, a check script or a CI job, or write shell in `build/` | [references/tests-and-ci.md](references/tests-and-ci.md) |
| say what a version contained, or pick a number that was used before | [docs/VERSION-HISTORY.md](../../../docs/VERSION-HISTORY.md) |

## 1. Settle the version before you run anything

**Ask the user whether to bump, with `AskUserQuestion`; never pick one
silently.** The version is durable: it is in the ZIP filename and is what the user
quotes when triaging field reports. Propose a bump from what changed:

- **Patch** (`0.2.0` → `0.2.1`): bug fixes, internal refactors, no user-visible
  behavior change.
- **Minor** (`0.2.0` → `0.3.0`): new features, new SAPI behaviors, new Control
  Panel surfaces, default-behavior changes that the user will notice.
- **Major** (`0.2.0` → `1.0.0`): breaking changes (registry layout, voice id
  renames, data dir contract changes, `settings.json` schema breaks).

For the last shipped version, check `dist/` for prior ZIPs. If the user has not
shipped this round of changes before, the last `dist/` filename is the baseline;
if they have, infer from the most recent ZIP. Compare it with "Where it stands" in
[docs/VERSION-HISTORY.md](../../../docs/VERSION-HISTORY.md).

**`<VstVersion>` in [Directory.Build.props](../../../Directory.Build.props) names
the version being built, not the last one shipped.** Both platforms' packers
default to it, so one number produces both artifacts. **Bump it when a version's
work begins, and still pass the version explicitly on a release run.** The old
rule, "the version just shipped", was fine while the packer only ran by hand. It
changed on 2026-08-27, when CI's `pack` job began running `pack-tar.sh` with no
`-v` on every push. A default naming the last shipped version would make CI
produce a tarball named after a release that already exists, and a local run with
no `-v` would overwrite the genuine artifact in `dist/`. Bumping at the start
means every CI artifact is honestly a pre-release build of the thing being built.

## 2. Pack

For a release, first prepare the files that end up inside the artifacts: step 1 of
[docs/RELEASING.md](../../../docs/RELEASING.md).

### Linux

**The tarball is canonical; the other three are built from the tree `pack-tar.sh`
composed.** They publish nothing themselves, so they inherit the tarball's
assertions. The snap and the Flatpak re-ask the cheap ones through
[check-composed-tree.sh](../../../build/check-composed-tree.sh); `pack-appimage.sh`
does not use that file. It has inline copies of four of its checks (version, native
`vst-ctl`, no models, no CUDA provider), so ask whether a new check belongs there too.
The Flatpak checks the tree *inside the tarball*, because on Flathub the tarball is
its only source.
(Tarball and AppImage since 2026-08-24; all four since 0.2.17, 2026-09-25.)

```bash
bash build/build-espeak.sh       # ~2 min, only when the espeak-ng payload is stale
bash build/pack-tar.sh -v <X.Y.Z> && bash build/pack-snap.sh -v <X.Y.Z> --grade stable \
  && bash build/pack-flatpak.sh -v <X.Y.Z> --test-install && bash build/pack-appimage.sh -v <X.Y.Z>
```

- **Tarball first, and a failed tarball means nothing else is built.** For only the
  tarball and the AppImage:
  `bash build/pack-tar.sh -v <X.Y.Z> && bash build/pack-appimage.sh -v <X.Y.Z>`.
  `pack-appimage.sh` refuses a composed tree whose binaries report a different
  version, so the artifacts of one release cannot come from two builds.
- `pack-tar.sh` refuses to run without the espeak-ng payload, or with one built
  from another pin; that is when to run `build-espeak.sh`.
- `--test-install` installs the Flatpak on this machine. Leave it out on a machine
  you cannot afford to disturb, and restore the user's own setup afterwards
  ([docs/RELEASING.md](../../../docs/RELEASING.md), step 2).
- `pack-snap.sh` needs `snapcraft` (LXD by default, `--destructive-mode` on an
  Ubuntu 24.04 machine) and `pack-flatpak.sh` needs `flatpak-builder`. Neither
  store is reachable from a cloud session, so there both are built only by CI's
  `snap` and `flatpak` jobs. Where a store tool is missing, pack the tarball and the
  AppImage and take the rest from CI, where a release needs the stable-grade snap
  ([docs/RELEASING.md](../../../docs/RELEASING.md), step 5). The checklist that still needs a real Kubuntu and
  Ubuntu desktop is in [STORE-SUBMISSION.md](../../../docs/STORE-SUBMISSION.md).
- **The order users are offered is snap, Flatpak, AppImage, tarball.** The snap is
  what the Ubuntu App Center installs and Kubuntu's Discover lists; the Flatpak is
  Flathub, which Discover lists too.
- **Since 0.2.11 the Linux archive as a whole is GPL-3.0-or-later**, because it
  distributes espeak-ng. The repository's own source stays MIT. Details:
  [references/linux-packer.md](references/linux-packer.md).

### Windows

```powershell
.\build\pack-zip.ps1 -Version <X.Y.Z>
```

Without a Windows machine, take the ZIP from CI's `build` job, which runs this
script. The script throws on any publish failure (`$ErrorActionPreference = 'Stop'` plus
`$LASTEXITCODE` checks per step), so a non-zero exit means the build is broken and
no ZIP is produced. Show the user the relevant `dotnet publish` output; do not
paper over it. On success it prints the final ZIP path and size at the end: relay
both verbatim.

## 3. Tag it, in the same sitting

**Pack, verify, tag, in one sitting. A release that is not tagged cannot be found
again.** Tag the commit the artifacts were packed from, with that version's
release notes as the message:

```bash
git tag -a --cleanup=verbatim v<X.Y.Z> -m "$(sed -n '/^# VibeSuperTonic v<X.Y.Z>$/,/^---$/p' RELEASE_NOTES.md)"
```

**Do not push the tag. The user pushes, or asks you to**: tags are theirs to
publish.

For the Linux artifacts, "verify" is the smoke test on the extracted tarball and
opening the AppImage once ([docs/RELEASING.md](../../../docs/RELEASING.md), step 2).
That says nothing about a Windows ZIP: test it on Windows, or tell the user it is
untested. Before tagging, check that
`RELEASE_NOTES.md` has this version's section: without it the command above still
succeeds and writes an empty message.

The rule exists because the first eight releases were **not** tagged, and on
2026-08-28 they had to be reconstructed from artifact timestamps. Three of the six
landed within a minute of a commit and are trustworthy; three are placed against
gaps of hours to four days and say so in their own tag message. That worked only
because the artifacts were still on disk: a cleanup was about to remove the last
two copies of 0.2.9 with no tag to rebuild from. The moment an artifact is
deleted, an untagged release becomes a tree nobody can identify.

Then record what shipped in [docs/VERSION-HISTORY.md](../../../docs/VERSION-HISTORY.md).

## Never bypass the scripts

Do **not** use ad-hoc `dotnet build` or `dotnet publish` to produce a shippable
artifact, on either platform. **If a packaging script appears broken, fix the
script**; do not run its `dotnet publish` calls by hand as a workaround. The
composition step (strip PDBs, generate the license and install texts, archive) is
part of what makes the output shippable, and a manual publish produces a `bin/`
tree that the user cannot drop on a fresh machine. The same holds for a script
that does not exist yet: "there is no packer for this" is a reason to write one,
never a reason to hand-roll an archive once.

The Windows script is canonical because it:

- Publishes Engine x64 + x86 (framework-dependent, COM in-proc) AND Launcher x64
  (self-contained single-file). Skipping x86 silently breaks 32-bit SAPI hosts
  (Balabolka, some Narrator paths). Skipping self-contained means the user needs
  .NET preinstalled.
- Composes the portable folder layout (`engine/x64`, `engine/x86`, `models/onnx`,
  `models/voice_styles`, `samples/`, manifest, license, install notes). Anything
  that hand-rolls this layout will drift.
- Strips `*.pdb` from `engine/` to keep the ZIP small.
- Generates `LICENSE-MODELS.txt` (the OpenRAIL-M acceptance note the user agrees to
  when models download from Hugging Face) and `INSTALL.txt`.

What the Linux packer composes and asserts is in
[references/linux-packer.md](references/linux-packer.md).
