#!/usr/bin/env bash
#
# Build a portable VibeSuperTonic release tarball for Linux.
#
#     bash build/pack-tar.sh [-v X.Y.Z]
#
# Publishes all four binaries, composes the portable layout, and archives it to
# dist/VibeSuperTonic-<version>-linux-x64.tar.gz.
#
# This is the canonical Linux packer and the counterpart to build/pack-zip.ps1.
# Do NOT hand-roll a tarball out of `dotnet publish` output: the composition
# step here is most of what makes the result droppable on a fresh machine, and
# the assertions below are the only thing standing between a green build and an
# archive that is quietly wrong.
#
# ---------------------------------------------------------------------------
# The assertions (.claude/skills/release/references/linux-packer.md states
# how many), and why each exists. Every one of them exists because the
# failure it catches is SILENT — a green build, a plausible archive, and a defect
# that surfaces on someone else's machine.
#
#  1. ALL FOUR BINARIES REPORT THE SAME VERSION.
#     Publishing writes into per-project bin/ trees that nothing clears between
#     runs, so a binary that failed to rebuild survives from the previous run and
#     ships beside three that did. The failure is silent and the symptom is a UI
#     disagreeing with its daemon about a protocol. We publish into freshly
#     emptied directories AND then ask each SHIPPED file its version, because the
#     first guard is about this run and the second is about what is in the box.
#
#  2. THE SHIPPED vst-ctl IS A NATIVE ELF, NOT A MANAGED APPHOST.
#     `dotnet build` (and a publish that quietly skips AOT) leaves a managed
#     apphost that works perfectly and costs ~100 ms of runtime startup on every
#     hotkey press — against a 150 ms budget from key to feedback. It is the same
#     shape of file, so `file` alone cannot tell them apart; see _assert_native
#     for what actually discriminates.
#
#  3. NO MODELS ARE IN THE ARCHIVE.
#     They are ~380 MB and, more importantly, the OpenRAIL-M acceptance has to be
#     a human agreeing to something. The first-run screen downloads them behind
#     that acceptance. An archive that shipped them would make the licence screen
#     a lie.
#
#  4. NO CUDA PROVIDER LIBRARY IN THE ARCHIVE (Phase 8b).
#     330 MB against a 52 MB tarball, arriving by default with the GPU package
#     the backend links. The removal lives in Directory.Build.targets; its first
#     version sat in the backend csproj, looked right and built clean, and this
#     assertion is what found the 330 MB sitting in the composed tree.
#
#  5. install-gpu.sh FETCHES THE ORT VERSION THE DAEMON LINKS.
#     The provider library and libonnxruntime.so are one build split across two
#     files. A drift between them fails on the user's machine and nowhere else,
#     and this is the only place both numbers are visible at once.
#
#  6. THE GLIBC FLOOR HAS NOT RISEN (Phase 9).
#     Measured, not assumed: vst-ctl needs GLIBC_2.34 and everything else in the
#     tree needs 2.27 or lower, because vst-ctl is the only binary compiled here
#     — the rest arrive prebuilt from NuGet. The floor is therefore a property of
#     THIS machine's toolchain, it can rise under a distro upgrade with every
#     test still green, and the symptom is a user on a supported distro being
#     told GLIBC_2.39 is missing by a binary that worked yesterday.
#
# What is deliberately NOT here: the engine/x64 + engine/x86 split the Windows
# packer needs. That exists because the Windows engine is an in-process COM
# server and inherits its host's bitness. Nothing here is loaded into anyone
# else's process, so the binaries sit at the root and BaseDir resolves to the
# folder with no walk-up.
# ---------------------------------------------------------------------------

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        -v|--version) version="${2:-}"; shift 2 ;;
        -h|--help)
            sed -n '3,8p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 64 ;;
    esac
done

step() { printf '\n\033[36m>>> %s\033[0m\n' "$*"; }
info() { printf '    %s\n' "$*"; }
die()  { printf '\033[31merror: %s\033[0m\n' "$*" >&2; exit 1; }

# The espeak-ng export that separates a usable phonemiser from one that compiles,
# links, phonemises and gets the prosody wrong. It does not exist at the 1.52.0
# tag; it exists at the commit piper pins. Kept beside
# EspeakLibrary.TerminatorExport, which is the same string asked at runtime.
ESPEAK_TERMINATOR="espeak_TextToPhonemesWithTerminator"

# ------------------------------------------------------------------ version
#
# Defaults to <VstVersion> in Directory.Build.props — the single source of truth
# shared with pack-zip.ps1, so one number produces both artifacts. The Windows
# packer learned this the hard way: a hardcoded default kept naming ZIPs 0.2.0
# through four releases. Two packers with two defaults would repeat it across
# platforms, so this reads the same element.
if [[ -z "$version" ]]; then
    props="$root/Directory.Build.props"
    [[ -f "$props" ]] || die "Directory.Build.props not found at $props"
    # awk, not `sed | head -1`: awk exits by itself, so nothing takes SIGPIPE.
    version="$(awk '/<VstVersion>/ { sub(/.*<VstVersion>/, ""); sub(/<\/VstVersion>.*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$props")"
    [[ -n "$version" ]] || die "no non-empty <VstVersion> in $props"
    info "version not supplied; using <VstVersion> $version from Directory.Build.props"
fi

staging="$root/dist/release-linux/VibeSuperTonic"
tarball="$root/dist/VibeSuperTonic-$version-linux-x64.tar.gz"

# ------------------------------------------------------------------ publish
#
# Into emptied directories. See assertion 1: without this, a project that fails
# to build leaves the previous run's binary in place and it ships.
pub_daemon="$root/dist/build-linux/daemon"
pub_ui="$root/dist/build-linux/ui"
pub_ctl="$root/dist/build-linux/ctl"
pub_speechd="$root/dist/build-linux/speechd"
rm -rf "$root/dist/build-linux" "$staging"
trap 'rm -rf "$root/dist/build-linux"' EXIT
mkdir -p "$pub_daemon" "$pub_ui" "$pub_ctl" "$pub_speechd"

step "Publishing vibesupertonicd (linux-x64, self-contained)…"
dotnet publish "$root/src/VibeSuperTonic.Daemon/VibeSuperTonic.Daemon.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -o "$pub_daemon" --nologo --verbosity minimal \
    || die "daemon publish failed"

step "Publishing vibesupertonic-ui (linux-x64, self-contained)…"
dotnet publish "$root/src/VibeSuperTonic.Ui/VibeSuperTonic.Ui.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -o "$pub_ui" --nologo --verbosity minimal \
    || die "ui publish failed"

# NativeAOT. This is what a hotkey binding actually runs, so its startup is added
# to every press: 107 ms on the runtime, 6 ms compiled. PublishAot only takes
# effect on publish, which is exactly why a managed one can ship by accident.
step "Publishing vst-ctl (linux-x64, NativeAOT)…"
dotnet publish "$root/src/VibeSuperTonic.Ctl/VibeSuperTonic.Ctl.csproj" \
    -c Release -r linux-x64 \
    -o "$pub_ctl" --nologo --verbosity minimal \
    || die "vst-ctl publish failed"

# NativeAOT for a different reason from vst-ctl's. speech-dispatcher starts this
# once per session, so startup is not on the hotkey path — but Orca drives it
# dozens of times a minute for the whole session, and a managed build would keep
# a second .NET runtime resident beside the daemon's for as long as the user is
# logged in. That is the opposite of why the espeak echo path exists.
step "Publishing vst-speechd (linux-x64, NativeAOT)…"
dotnet publish "$root/src/VibeSuperTonic.SpeechD/VibeSuperTonic.SpeechD.csproj" \
    -c Release -r linux-x64 \
    -o "$pub_speechd" --nologo --verbosity minimal \
    || die "vst-speechd publish failed"

# ----------------------------------------------------------------- compose
step "Composing portable layout at $staging…"
mkdir -p "$staging"

# The daemon's runtime tree first, then the UI's on top. Both are self-contained
# and both are built from this same solution in this same run, so the shared
# framework assemblies they each carry are byte-identical and the overlay is a
# no-op for everything except each app's own files. Publishing them into one
# folder is what lets the product ship ONE copy of the .NET runtime instead of
# two, and it is safe only because of that "same run" clause — which assertion 1
# is what enforces.
cp -a "$pub_daemon/." "$staging/"
cp -a "$pub_ui/."     "$staging/"
cp -a "$pub_ctl/vst-ctl" "$staging/vst-ctl"
cp -a "$pub_speechd/vst-speechd" "$staging/vst-speechd"
rm -rf "$root/dist/build-linux"

# Debug symbols are large and nobody diagnoses a field report from them.
find "$staging" -name '*.pdb' -delete
find "$staging" -name '*.dbg' -delete

chmod 755 "$staging/vibesupertonicd" "$staging/vibesupertonic-ui" "$staging/vst-ctl" \
          "$staging/vst-speechd"

# models/ and data/ beside the binaries, both empty. models/ empty is what the
# first-run screen keys off ("no models present"), and there is deliberately no
# marker file anywhere: the folder may be read-only.
mkdir -p "$staging/models" "$staging/data"

# The manifest the first-run download reads — paths and the pinned SHA-256s it
# verifies against. Without it a release cannot fetch anything and says so, which
# is correct behaviour for a broken archive and a silly way to ship one.
[[ -f "$root/models-manifest.json" ]] || die "models-manifest.json missing from $root"
cp "$root/models-manifest.json" "$staging/models-manifest.json"

# The curated Piper voice catalog (P4). Beside models-manifest.json and for the
# same reason: it is what the Voices tab reads to offer anything at all, and an
# archive without it can list installed voices and download none. Generated by
# build/gen-piper-catalog.py against a pinned upstream revision; it carries URLs,
# sizes, SHA-256s and each voice's own licence, and NO voice bytes.
[[ -f "$root/piper-voices.json" ]] || die "piper-voices.json missing from $root.
       Generate it with: python3 build/gen-piper-catalog.py"
cp "$root/piper-voices.json" "$staging/piper-voices.json"

# Kokoro 82M (Stage 2) and Phonon 31M (Stage 3) voice catalogs: metadata + SHA-256
# pins only, zero model weights bundled.
[[ -f "$root/kokoro-voices.json" ]] || die "kokoro-voices.json missing from $root.
       Generate it with: python3 build/gen-kokoro-catalog.py"
cp "$root/kokoro-voices.json" "$staging/kokoro-voices.json"

[[ -f "$root/phonon-voices.json" ]] || die "phonon-voices.json missing from $root.
       Generate it with: python3 build/gen-phonon-catalog.py"
cp "$root/phonon-voices.json" "$staging/phonon-voices.json"

[[ -f "$root/bluetts-voices.json" ]] || die "bluetts-voices.json missing from $root.
       Generate it with: python3 build/gen-bluetts-catalog.py"
cp "$root/bluetts-voices.json" "$staging/bluetts-voices.json"

# The installer, and the keybinding logic it sources. Phase 5 wrote how to bind;
# the installer knows where things landed — the absolute path is only knowable at
# install time, which is why the split exists.
cp "$root/build/keybindings.sh" "$staging/keybindings.sh"
chmod 755 "$staging/keybindings.sh"

# The Speech Dispatcher installer (S4). Kept in build/ rather than written into
# the packer like install.sh, because unlike install.sh it is testable on its own
# — spike/speechd-s4-install/ drives THIS file against a private speech-dispatcher
# — and a script that only exists inside a heredoc cannot be tested at all.
cp "$root/build/speechd-install.sh" "$staging/speechd-install.sh"
chmod 755 "$staging/speechd-install.sh"

# The optional GPU pack's installer. The pack itself is ~3.1 GB against a 51 MB
# archive, so it is fetched on request from nuget.org and PyPI rather than
# shipped — see assertion 4, which is what stops it arriving by accident.
cp "$root/build/install-gpu.sh" "$staging/install-gpu.sh"
chmod 755 "$staging/install-gpu.sh"

# And the second vendor's: Intel OpenVINO, ~160 MB, fetched from PyPI by hash.
# Same rule — the pack never ships, only its installer. build/check-openvino-pack.sh
# (called beside assertion 4) asserts both halves.
cp "$root/build/install-openvino.sh" "$staging/install-openvino.sh"
chmod 755 "$staging/install-openvino.sh"

# And the vendor-neutral one: WebGPU over Vulkan (AMD, and any other Vulkan GPU),
# ~32 MB from PyPI by hash. Same rule - only the installer ships.
# build/check-webgpu-pack.sh (assertion 4c) asserts both halves.
cp "$root/build/install-webgpu.sh" "$staging/install-webgpu.sh"
chmod 755 "$staging/install-webgpu.sh"

# The two provider-choice helpers. Neither is required for the product to work —
# the daemon falls back on its own when a GPU fails mid-render — and both exist
# because "works" and "is right" are different:
#
#   vst-gpu-guard.sh  notices a GPU that has failed for the machine's reasons
#                     (the 2026-08-26 "GPU requires reset") and pins the CPU
#                     until it recovers, so the daemon stops paying a failed
#                     CUDA session on every start. It also un-pins, which is the
#                     half that keeps it from becoming a manual setting nobody
#                     remembers to undo.
#   vst-autotune.sh   routes on what the two providers actually cost for THIS
#                     user's text, from data/usage-stats.json, rather than on
#                     one sweep of one passage taken once.
#
# Meant for a timer; both do nothing most times they run.
for helper in vst-gpu-guard.sh vst-autotune.sh; do
    cp "$root/build/$helper" "$staging/$helper"
    chmod 755 "$staging/$helper"
done

# The store packages' desktop hook-up and listing (2026-09-25). They travel in
# the tarball because the snap and the Flatpak are both built FROM it, the way
# the AppImage is: that is what makes this tree's assertions theirs too, and it
# is what a Flathub manifest downloads. Harmless to a tarball user. install.sh
# still writes its own launcher, and sandbox-setup.sh refuses to run anywhere
# but inside an installed snap or Flatpak.
cp "$root/build/sandbox-setup.sh" "$staging/sandbox-setup.sh"
chmod 755 "$staging/sandbox-setup.sh"
app_id="io.github.hananel_hazan.VibeSuperTonic"
mkdir -p "$staging/desktop"
cp "$root/build/desktop/$app_id.desktop"      "$staging/desktop/$app_id.desktop"
cp "$root/build/desktop/$app_id.metainfo.xml" "$staging/desktop/$app_id.metainfo.xml"
cp "$root/build/vibesupertonic.png"           "$staging/desktop/$app_id.png"

# --- the phonemiser (P5) ----------------------------------------------------
#
# espeak-ng, built by build/build-espeak.sh from a pinned commit, in the layout
# EspeakLibrary.Probe looks for: the library and espeak-ng-data side by side in
# espeak/ beside the executable.
#
# NOT OPTIONAL, and not a dependency in the sense that word usually means. Every
# Piper voice is TRAINED on espeak's phoneme inventory, so a different phonemiser
# is not a degraded result — it is confident nonsense. Bundling it is also what
# the GPL-3.0 decision of 2026-08-24 bought: no apt package, no version to
# detect, no distro variation, and an archive that speaks Piper out of the box.
#
# Built separately rather than here because it clones a repository and compiles
# 30 dictionaries — two minutes that have nothing to do with this run, and a
# network fetch a release should not depend on. The pin check below is what
# stops that separation from letting a stale payload ship.
espeak_payload="${VST_ESPEAK_PAYLOAD:-$root/build/espeak-out/espeak}"
[[ -d "$espeak_payload" ]] || die "no espeak-ng payload at $espeak_payload.
       Piper voices cannot be spoken without it. Build it first:
           bash build/build-espeak.sh
       (about two minutes; it clones espeak-ng at the commit piper pins)"
cp -a "$espeak_payload" "$staging/espeak"

# --- the Apache-2.0 BlueTTS G2P library (Stage 4) ----------------------------
#
# polyg2p, compiled to a stripped C-ABI shared library by build/build-polyg2p.sh
# from a pinned upstream commit + Cargo.lock (Apache-2.0, zero GPL/eSpeak).
# Carries NO CC-BY-SA lexicons (permissive polyg2p_data_nolex/ downloads on
# demand with BlueTTS weights under models/bluetts/polyg2p_data/).
polyg2p_payload="${VST_POLYG2P_PAYLOAD:-$root/build/polyg2p-out/polyg2p}"
[[ -d "$polyg2p_payload" ]] || die "no polyg2p payload at $polyg2p_payload.
       BlueTTS non-Hebrew phonemisation needs libpolyg2p.so. Build it first:
           bash build/build-polyg2p.sh"
cp -a "$polyg2p_payload" "$staging/polyg2p"
[[ -f "$polyg2p_payload/LICENSE-POLYG2P.txt" ]] || die "LICENSE-POLYG2P.txt missing from $polyg2p_payload"
cp "$polyg2p_payload/LICENSE-POLYG2P.txt" "$staging/LICENSE-POLYG2P.txt"

[[ -f "$root/README.md" ]] && cp "$root/README.md" "$staging/README.md"
[[ -f "$root/LICENSE" ]]   && cp "$root/LICENSE"   "$staging/LICENSE.txt"

# Benchmark sample text. `vst-ctl benchmark` reads it; it is replaceable.
if [[ -d "$root/samples" ]]; then
    mkdir -p "$staging/samples"
    cp -a "$root/samples/." "$staging/samples/"
fi

# ---------------------------------------------------------------- assertions
step "Checking the composed tree…"

# --- 1. one version, from the files that are actually in the box -------------
v_daemon="$("$staging/vibesupertonicd"   --version 2>/dev/null || echo FAILED)"
v_ui="$(    "$staging/vibesupertonic-ui" --version 2>/dev/null || echo FAILED)"
v_ctl="$(   "$staging/vst-ctl"           --version 2>/dev/null || echo FAILED)"
v_speechd="$("$staging/vst-speechd"       --version 2>/dev/null || echo FAILED)"
info "vibesupertonicd   $v_daemon"
info "vibesupertonic-ui $v_ui"
info "vst-ctl           $v_ctl"
info "vst-speechd       $v_speechd"
if [[ "$v_daemon" != "$v_ui" || "$v_daemon" != "$v_ctl" || "$v_daemon" != "$v_speechd" ]]; then
    die "the four binaries do not agree on a version — a stale one survived a publish"
fi
# And they must agree with the archive's NAME, or the tarball lies about itself.
if [[ "$v_daemon" != "$version" ]]; then
    die "binaries report $v_daemon but the archive would be named $version.
       <VstVersion> in Directory.Build.props is $(awk '/<VstVersion>/ { sub(/.*<VstVersion>/, ""); sub(/<\/VstVersion>.*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$root/Directory.Build.props").
       Pass -v to name the archive, but the binaries take their version from the
       props file — change it there and rebuild, do not rename the box."
fi

# --- 2. vst-ctl is native, not a managed apphost -----------------------------
#
# `file` says "ELF 64-bit LSB pie executable" for BOTH, so it cannot discriminate
# and the CI check that greps for ELF only catches a catastrophically wrong file.
# What actually separates them:
#
#   - a managed apphost is a ~70 KB shim that loads a companion vst-ctl.dll;
#     the .dll's presence beside it is the giveaway, and its absence is required.
#   - the AOT binary carries the whole runtime, so it is megabytes, not kilobytes.
#
# Both conditions, because either alone has a plausible false pass: a publish
# could omit the .dll for another reason, and a future managed single-file host
# could be large.
_assert_native() {
    local exe="$1" name; name="$(basename "$exe")"
    local ftype; ftype="$(file -b "$exe")"
    [[ "$ftype" == *'ELF 64-bit'* ]] \
        || die "$name is not an ELF binary: $ftype"
    [[ -e "$exe.dll" ]] \
        && die "$name.dll is present beside $name — that is a MANAGED apphost.
       PublishAot did not take effect. The binary works perfectly, so nothing
       else will tell you: for vst-ctl it costs ~100 ms on every hotkey press,
       and for vst-speechd it keeps a second .NET runtime resident for the whole
       login session."
    local bytes; bytes=$(stat -c%s "$exe")
    (( bytes >= 1048576 )) \
        || die "$name is only $bytes bytes; a NativeAOT build is megabytes.
       This is a managed apphost or a truncated copy."
    info "$name is native ($(numfmt --to=iec "$bytes"))"
}
_assert_native "$staging/vst-ctl"
_assert_native "$staging/vst-speechd"

# --- 3. no models in the archive ---------------------------------------------
# Captured, not piped to `grep -q .`: an early-exiting consumer is the SIGPIPE shape.
found_models="$(find "$staging/models" -type f)"
if [[ -n "$found_models" ]]; then
    die "models/ is not empty. The archive must ship NO models — they download on
       first run behind the OpenRAIL-M acceptance, and shipping them makes that
       screen a lie."
fi
# A belt-and-braces sweep: an .onnx or .onnx_data anywhere in the tree means something copied
# a model in by a route models/ does not cover.
found_onnx="$(find "$staging" \( -name '*.onnx' -o -name '*.onnx_data' \))"
if [[ -n "$found_onnx" ]]; then
    die "an .onnx/.onnx_data file is in the staging tree; the archive must ship no models"
fi
info "models/ is empty, as it must be"

# --- 3b. the voice catalog ships, and ships no voices -------------------------
# The catalog is a list of things to download, so "no models in the archive" has
# to hold for it too — and it would fail differently from a stray .onnx. A
# generator bug that inlined weights would produce one enormous JSON file that
# the sweep above cannot see: it is not called *.onnx and is not under models/.
#
# The other three checks are the ones that make the file worth shipping at all.
# A voice with no sha256 downloads unverified, a voice with no https url cannot
# download, and a voice with no licence text puts an empty gate in front of a
# person — and all three produce a catalog that loads perfectly and is wrong,
# which is this packer's whole reason for existing.
_assert_catalog() {
    command -v python3 >/dev/null || die "python3 is needed to check the voice catalogs.
       It is the same interpreter build/gen-*-catalog.py runs on. Skipping the
       check is not an option: an unverified catalog ships voices that download
       without a hash."

    local pair name script file bytes
    for pair in \
        "piper-voices.json:check-piper-catalog.py" \
        "kokoro-voices.json:check-kokoro-catalog.py" \
        "phonon-voices.json:check-phonon-catalog.py" \
        "bluetts-voices.json:check-bluetts-catalog.py"; do
        name="${pair%%:*}"
        script="${pair#*:}"
        file="$staging/$name"
        [[ -f "$file" ]] || die "$name is missing from $staging"
        bytes=$(stat -c%s "$file")

        # Catalogs are pure metadata (tens/hundreds of KB). >= 1 MiB means weight data leaked in.
        (( bytes < 1048576 )) || die "$name is $(numfmt --to=iec "$bytes").
       A catalog is metadata; this is large enough to be carrying voice data."

        python3 "$root/build/$script" "$file" \
            || die "$name did not pass its checks"
    done
}
_assert_catalog

# --- 3d. nothing in the archive needs ICU ------------------------------------
#
# .NET probes for libicuuc/libicudata at PROCESS START unless the app declares
# invariant globalization, and ABORTS if it finds none — before Main, so there is
# no message from the program, only the runtime's. Every desktop has ICU, so this
# is invisible until the first machine that has not got one, and INSTALL.txt
# promises "No runtime to install. All four binaries carry what they need."
#
# vibesupertonic-ui was that binary. Measured 2026-08-27: it probed libicuuc.so
# .78, .79, .80 and .81 in turn, and CI's bare ubuntu:22.04 container had none.
# vst-ctl is NativeAOT and ships no runtimeconfig.json, so it is covered by its
# csproj and by the smoke test rather than here.
for cfg in "$staging"/*.runtimeconfig.json; do
    [[ -e "$cfg" ]] || continue
    grep -q '"System.Globalization.Invariant": *true' "$cfg" \
        || die "$(basename "$cfg") does not declare invariant globalization.
       That binary probes for libicu at startup and aborts if the machine has
       none — which every desktop does have, so this fails only for the users
       least able to diagnose it. Set <InvariantGlobalization>true in its csproj."
done
info "no binary in the archive needs ICU"

# --- 3c. the phonemiser is the one we built, and it works (P5) ---------------
#
# THREE FAILURES, ALL SILENT, ALL IN THE SAME DIRECTORY.
#
#   The revision.   The pin lives in build/build-espeak.sh. Nothing rebuilds the
#                   payload when it moves, so an espeak-out/ from last month
#                   composes into this archive without complaint — a library from
#                   a revision nobody chose, possibly one without the terminator
#                   function, and the symptom is prosody rather than a failure.
#
#   The link line.  A build that quietly picked up libsonic or libpcaudio because
#                   they were installed HERE produces an archive that works on
#                   this machine and nowhere else. `file` cannot see it and the
#                   daemon only discovers it at the first press.
#
#   The data.       A missing dictionary makes espeak-ng exit 0, print one line
#                   to stderr that nothing reads, and return NO phonemes. That
#                   reaches a user as a voice they downloaded, accepted a licence
#                   for, installed, selected — and which then says nothing at all.
#                   So this is behavioural: every espeak voice the catalog names
#                   phonemises a probe sentence against the SHIPPED data, and
#                   exit code, stdout and stderr all have to be right. The three
#                   names disagree in ways no rule predicts (no_NO -> nb ->
#                   no_dict), which is also why nothing here maps between them.
_assert_espeak() {
    local dir="$staging/espeak"
    local info="$dir/BUILD-INFO"
    [[ -f "$info" ]] || die "espeak/BUILD-INFO is missing — the payload was not composed by build/build-espeak.sh"

    local pin_script pin_payload
    pin_script="$(awk -F= '/^PIN=/ { print $2; exit }' "$root/build/build-espeak.sh" | awk '{print $1}')"
    pin_payload="$(awk '/^pin / { print $2; exit }' "$info")"
    [[ -n "$pin_script" ]] || die "could not read PIN from build/build-espeak.sh"
    [[ "$pin_script" == "$pin_payload" ]] || die "the espeak payload was built at $pin_payload but build-espeak.sh pins $pin_script.
       Rebuild it: bash build/build-espeak.sh --clean"

    # A GLOB, NOT `ls | head -1`, AND THAT IS NOT A STYLE PREFERENCE. `ls` into
    # `head` under `set -o pipefail` gives the assignment ls's 141 when head
    # closes the pipe first, and `set -e` turns that into a packer that dies
    # with NO MESSAGE. It is a race — one matching file usually finishes writing
    # before head exits — so it passed for a dozen releases and then failed on
    # 2026-08-30 under load, exactly the way an intermittent CI failure arrives.
    # The same trap is documented against assertion 5 below; this line was the
    # one it was not applied to.
    local libs=("$dir"/libespeak-ng.so*)
    local lib="${libs[0]}"
    [[ -e "$lib" ]] || die "no libespeak-ng.so* in $dir"

    # grep -c, not grep -q, and install-gpu.sh already carries this note for the
    # same reason: grep -q exits at the first match while nm is still writing
    # thousands of symbols, so under `set -o pipefail` a SUCCESSFUL match can
    # arrive as 141 — and this check would then report that the export is
    # missing when it is present. A check that lies in that direction is worse
    # than no check.
    (( $(nm -D "$lib" 2>/dev/null | grep -c "$ESPEAK_TERMINATOR") > 0 )) \
        || die "the shipped libespeak-ng has no $ESPEAK_TERMINATOR.
       It is newer than the 1.52.0 release and older builds do not have it. Without
       it there is no way to tell a clause that ends a sentence from one that does
       not, so every input collapses to one sentence and the punctuation the model
       was trained on is absent — working-looking audio with wrong prosody."

    local needed
    needed="$(objdump -p "$lib" | awk '/NEEDED/ {print $2}' | sort | tr '\n' ' ')"
    [[ "$needed" == "libc.so.6 libm.so.6 " ]] \
        || die "the shipped libespeak-ng links more than libc and libm: $needed
       A build that picked up libsonic or libpcaudio from this machine works here
       and nowhere else. build/build-espeak.sh turns both off."

    [[ -d "$dir/espeak-ng-data" ]] || die "espeak/espeak-ng-data is missing.
       A library with no data produces no phonemes, from an install that looks complete."

    # THE SHIPPED BINARY, not the build output. It is 27 KB, it is in the archive
    # because it renders the short-utterance voice (docs/SPEECHD-PLAN.md), and
    # using it here means the check exercises exactly what a user will run.
    local bin="$dir/espeak-ng"
    [[ -x "$bin" ]] || die "no espeak-ng binary in $dir.
       It renders single characters and key names in 3.3 ms where the neural path
       takes 383, and it is what makes the archive need no espeak-ng package.
       Re-run: bash build/build-espeak.sh"

    # It must find the library beside it rather than one on the machine. The
    # binary links its SONAME, so the shipped library has to BE that name — a
    # versioned filename would send it to the loader path, where it would find
    # the distro's espeak-ng on this machine and nothing at all on a user's.
    local bin_needs
    bin_needs="$(objdump -p "$bin" | awk '/NEEDED/ {print $2}' | sort | tr '\n' ' ')"
    [[ "$bin_needs" == "libc.so.6 libespeak-ng.so.1 " ]] \
        || die "the shipped espeak-ng binary links $bin_needs
       It must link our libespeak-ng.so.1 and libc, and nothing else."
    [[ -e "$dir/libespeak-ng.so.1" ]] \
        || die "the shipped library is not named libespeak-ng.so.1, which is the
       SONAME espeak-ng links against. It would load the machine's espeak-ng
       instead — working here, silent on a user's machine."

    # AND IT MUST FIND THAT LIBRARY WITH NO HELP FROM THE ENVIRONMENT. The check
    # above proves the shipped library carries the name the binary asks for; it
    # does NOT prove the loader will look in the directory they share. Nothing
    # makes it look there except an $ORIGIN runpath, and until 2026-08-28 there
    # was none — cmake had baked in the BUILD MACHINE's install prefix, because
    # espeak-ng's own CMakeLists sets the target's INSTALL_RPATH and a target
    # property beats -DCMAKE_INSTALL_RPATH.
    #
    # THE CHECKS BELOW USED TO EXPORT LD_LIBRARY_PATH="$dir", AND THAT IS WHAT
    # HID IT — with the path exported, every probe passed while the binary
    # shipped to users could not start at all:
    #
    #   error while loading shared libraries: libespeak-ng.so.1: cannot open ...
    #
    # on any machine without espeak-ng installed, and on a machine WITH it, the
    # distro's library silently instead of ours. So nothing is exported here any
    # more: the probes below run with the environment a user has, which is the
    # only way they say anything about the archive.
    local runpath
    # No `exit` in the awk: it would close the pipe while objdump is still
    # writing, which is the SIGPIPE trap the probes below document. A first-match
    # flag reads to the end and costs nothing at this size.
    runpath="$(objdump -p "$bin" | awk '/RUNPATH|RPATH/ && !seen {print $2; seen=1}')"
    [[ "$runpath" == "\$ORIGIN"* ]] || die "the shipped espeak-ng has runpath $(printf %q "$runpath").
       It must begin with \$ORIGIN so the loader finds the libespeak-ng.so.1 sitting
       beside it. Without that it resolves through the ordinary loader path: the
       distro's library on a machine that has one, and nothing at all on a machine
       that does not — which is every machine bundling exists to serve.
       Fix is in build/build-espeak.sh: -DCMAKE_EXE_LINKER_FLAGS='-Wl,-rpath,\$ORIGIN'."

    # WHICH LIBRARY THE LOADER ACTUALLY PICKS, which is the property itself
    # rather than a proxy for it — and the only one of these three checks that
    # catches the regression ON THE BUILD MACHINE. Found by sabotage: with the
    # runpath assertion above disabled and a payload built without $ORIGIN, the
    # bare-environment probe below still PASSED here, because the build machine
    # is precisely the one place the baked-in absolute path exists. It would have
    # gone red only on a user's machine, which is the failure mode this whole
    # assertion is about.
    local resolved
    resolved="$(env -i LD_TRACE_LOADED_OBJECTS=1 "$bin" 2>/dev/null \
                | awk '/libespeak-ng\.so\.1 =>/ && !seen {print $3; seen=1}')"
    [[ "$resolved" == "$dir/"* ]] || die "the shipped espeak-ng loads libespeak-ng.so.1 from
       $(printf %q "${resolved:-nowhere}")
       rather than from the payload beside it ($dir).
       It is running against the machine's espeak-ng, so the archive is being
       checked against a library it does not ship — and on a machine with no
       espeak-ng installed the binary would not start at all."

    # A BARE ENVIRONMENT, because that is the one the user has. env -i drops
    # LD_LIBRARY_PATH along with everything else, so this fails if the runpath
    # above ever stops working, whatever the reason.
    # THROUGH A FILE, NOT A PIPE INTO `head -c 4`, and this is the line that
    # taught the lesson. espeak-ng writes a whole WAV; head takes four bytes and
    # closes the pipe; espeak-ng takes SIGPIPE; `set -o pipefail` hands the
    # assignment its 141 and `set -e` ends the packer WITH NO MESSAGE. Whether
    # it happens is a race between espeak finishing and head exiting — a small
    # WAV usually fits the pipe buffer — so it passed for every release from P5
    # until 2026-08-30, when four packs in a row under load lost that race
    # twice. An intermittent, silent packer death is worse than a wrong answer.
    local probe_dir prev_trap
    probe_dir="$(mktemp -d)"
    _espeak_probe_dir="$probe_dir"
    prev_trap="$(trap -p EXIT || true)"
    trap 'rm -rf "${_espeak_probe_dir:-}"' EXIT

    local bare
    env -i "$bin" --path="$dir" -v en --stdout "test" \
        >"$probe_dir/.espeak-bare.wav" 2>"$probe_dir/.espeak-bare.err" || true
    bare="$(head -c 4 "$probe_dir/.espeak-bare.wav")"
    [[ "$bare" == "RIFF" ]] || die "the shipped espeak-ng cannot render with an empty environment.
       It returned $(printf %q "$bare") rather than a WAV. This is what a user's
       machine looks like, and this binary is the voice that is supposed to be
       unable to fail — docs/SPEECHD-PLAN.md trap 16.
       $(cat "$probe_dir/.espeak-bare.err" 2>/dev/null)"
    rm -f "$probe_dir/.espeak-bare.err"

    local probe="1 2 3, this is a test."
    local voices bad=0
    mapfile -t voices < <(python3 -c '
import json, sys
c = json.load(open(sys.argv[1]))
v = {
    e.get("espeakVoice", "")
    for e in c["voices"]
    if str(e.get("phonemeType") or "espeak").strip().lower() == "espeak"
} - {""}
kc = json.load(open(sys.argv[2]))
for e in kc.get("voices", []):
    if str(e.get("phonemizer") or "").strip().lower() == "espeak":
        ev = str(e.get("espeakVoice") or "").strip()
        if ev.lower() in ("ja", "zh", "cmn"):
            sys.exit(f"kokoro catalog illegally requests espeak for CJK voice: {ev}")
        if ev:
            v.add(ev)
if not v:
    sys.exit("the catalogs name no espeakVoice")
print("\n".join(sorted(v)))
' "$staging/piper-voices.json" "$staging/kokoro-voices.json")

    # mapfile's exit status is mapfile's, NOT the process substitution's, so a
    # python that died leaves an EMPTY array and a `|| die` that never fires —
    # and a loop over nothing is a check that passes without looking. That is the
    # exact failure shape every assertion in this file exists to catch, so it is
    # worth catching in the assertion itself.
    (( ${#voices[@]} > 0 )) || die "no espeak voices came back from the shipped catalog.
       Either piper-voices.json names none — regenerate it with
       python3 build/gen-piper-catalog.py — or python3 failed to read it. Skipping
       this check is not an option: it is the only thing that proves the shipped
       dictionaries match the voices the catalog offers."

    local v out err rc errfile="$probe_dir/.espeak-probe.err"
    for v in "${voices[@]}"; do
        # rc captured on the same line: `$?` inside the `then` of `if !` is the
        # status of the negation (always 0), which made this message say "exited 0".
        rc=0
        out="$("$bin" --path="$dir" -v "$v" -q --ipa -- "$probe" 2>"$errfile")" || rc=$?
        if (( rc != 0 )); then
            echo "       $v: espeak-ng exited $rc" >&2; bad=1; continue
        fi
        err="$(cat "$errfile")"
        if [[ -n "$err" ]]; then
            echo "       $v: $err" >&2; bad=1
        elif [[ -z "${out//[[:space:]]/}" ]]; then
            echo "       $v: produced no phonemes" >&2; bad=1
        fi
    done

    # AUDIO, not just phonemes. Synthesis is a different path through the library
    # from phonemisation, and it is the one the echo voice uses — so a payload
    # that phonemises 32 voices and renders no audio would pass every check above.
    # A file, not a pipe — see the bare-environment probe above.
    local wav
    "$bin" --path="$dir" -v en --stdout "test" >"$probe_dir/.espeak-audio.wav" 2>"$errfile" || true
    wav="$(head -c 4 "$probe_dir/.espeak-audio.wav")"
    [[ "$wav" == "RIFF" ]] || die "the shipped espeak-ng produced no audio.
       It phonemises, so the data is fine — but --stdout returned $(printf %q "$wav")
       rather than a WAV, and that is the path the short-utterance voice renders on.
       $(cat "$errfile")"

    rm -rf "$probe_dir"
    _espeak_probe_dir=""
    if [[ -n "$prev_trap" ]]; then eval "$prev_trap"; else trap - EXIT; fi
    (( bad == 0 )) || die "one or more espeak voices the catalog offers cannot be phonemised by the
       shipped data. Every one of them is a voice a user can download, accept a
       licence for, install and select, which then produces silence."

    info "espeak-ng $(awk '/^described/ {print $2}' "$info"), ${#voices[@]} voices phonemise and it renders audio in a bare environment, $(ls "$dir"/espeak-ng-data/*_dict | wc -l) dictionaries"
}
_assert_espeak

# --- 3c-2. the BlueTTS polyg2p C-ABI library is pinned, minimal, and works ---
_assert_polyg2p() {
    local dir="$staging/polyg2p"
    local info="$dir/BUILD-INFO"
    local lib="$dir/libpolyg2p.so"
    [[ -f "$info" ]] || die "polyg2p/BUILD-INFO is missing — the payload was not composed by build/build-polyg2p.sh"
    [[ -f "$lib" ]] || die "polyg2p/libpolyg2p.so is missing from $staging"
    [[ -f "$staging/LICENSE-POLYG2P.txt" ]] || die "LICENSE-POLYG2P.txt is missing from $staging"

    local pin_script pin_payload
    pin_script="$(awk -F= '/^PIN=/ { print $2; exit }' "$root/build/build-polyg2p.sh" | awk '{print $1}')"
    pin_payload="$(awk '/^pin / { print $2; exit }' "$info")"
    [[ -n "$pin_script" ]] || die "could not read PIN from build/build-polyg2p.sh"
    [[ "$pin_script" == "$pin_payload" ]] || die "the polyg2p payload was built at $pin_payload but build-polyg2p.sh pins $pin_script.
       Rebuild it: bash build/build-polyg2p.sh --clean"

    local sym
    for sym in polyg2p_create polyg2p_phonemize polyg2p_free_string polyg2p_destroy; do
        (( $(nm -D "$lib" 2>/dev/null | grep -c " ${sym}\$") > 0 )) \
            || die "shipped libpolyg2p.so does not export $sym"
    done

    local needed dep
    needed="$(objdump -p "$lib" | awk '/NEEDED/ {print $2}' | sort)"
    while IFS= read -r dep; do
        [[ -z "$dep" ]] && continue
        case "$dep" in
            libc.so.*|libm.so.*|libgcc_s.so.*|ld-linux-*.so.*) ;;
            *) die "shipped libpolyg2p.so links unexpected library: $dep" ;;
        esac
    done <<<"$needed"

    env -i PATH="$PATH" python3 - "$lib" <<'PY' \
        || die "shipped libpolyg2p.so failed its bare-environment C-ABI probe"
import ctypes, sys
lib = ctypes.CDLL(sys.argv[1])
lib.polyg2p_create.argtypes = [ctypes.c_char_p]
lib.polyg2p_create.restype = ctypes.c_void_p
lib.polyg2p_phonemize.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p]
lib.polyg2p_phonemize.restype = ctypes.c_void_p
lib.polyg2p_free_string.argtypes = [ctypes.c_void_p]
lib.polyg2p_destroy.argtypes = [ctypes.c_void_p]

h = lib.polyg2p_create(None)
assert h, "polyg2p_create returned null"
try:
    for lang, text in [
        (b"en", b"Hello world."),
        (b"es", b"Hola mundo."),
        (b"es-419", b"Hola mundo."),
        (b"it", b"Ciao mondo."),
        (b"de", b"Hallo Welt."),
        (b"ru", "Привет мир.".encode("utf-8")),
    ]:
        ptr = lib.polyg2p_phonemize(h, text, lang)
        assert ptr, f"polyg2p_phonemize returned null for {lang!r}"
        s = ctypes.c_char_p(ptr).value.decode("utf-8")
        lib.polyg2p_free_string(ptr)
        assert s.strip(), f"empty IPA for {lang!r}"
finally:
    lib.polyg2p_destroy(h)
PY
    info "polyg2p ${pin_payload:0:12} ($(numfmt --to=iec "$(stat -c%s "$lib")")), 4 C-ABI exports, 6 languages verified"
}
_assert_polyg2p

# --- 3e. the Speech Dispatcher module, and the installer that registers it ----
#
# Delegated to build/check-speechd-payload.sh, which holds the reasoning and can
# be run against any composed tree in a second — that is what makes it possible
# to sabotage, and an assertion nobody has watched fail is not evidence.
#
# THE MODULE IS NOT A PROGRAM ANYBODY RUNS, which is what makes every failure
# here quiet. speech-dispatcher spawns it, reads one line, and on anything it
# does not like DROPS THE MODULE — the user's only symptom is that VibeSuperTonic
# is missing from the synthesizer list, with no error on any screen they can
# reach. So the check is behavioural: ask it the same question the server will.
#
#   INIT is the reply the server acts on. 299 means loaded; 399 means the module
#   refused, which it does when the espeak payload is not beside it. Running the
#   SHIPPED binary in the COMPOSED tree is the point — it proves espeak/ landed
#   where the module looks for it, which no file listing can.
#
# And the installer, which is the piece that can silence a machine. Two things
# are asked of it here, both hermetic — no speech-dispatcher, no display, no
# models, so this runs in CI's bare container as well as on a desktop:
#
#   - `--check` in a scratch config home must pass and must name the module in
#     THIS tree. That is trap 13's assertion in the only form a packer can make
#     it: the path a config would be given is a path that exists.
#   - a real install attempt must REFUSE, because the archive ships no voices
#     (assertion 3). A registered module with nothing to say is trap 14, and the
#     refusal is what keeps a fresh extract from producing one.
_assert_speechd() {
    bash "$root/build/check-speechd-payload.sh" "$staging" \
        || die "the Speech Dispatcher payload did not pass its checks"
}
_assert_speechd

# --- 4. the GPU provider is NOT in the archive, and its installer agrees ------
#
# libonnxruntime_providers_cuda.so is 330 MB against a 51 MB archive, and it
# arrives by default with the Gpu.Linux package — the backend csproj removes it
# with an MSBuild target, which is exactly the kind of thing that stops working
# quietly under an SDK bump. The archive doubling in size is not something the
# publish step will complain about.
for unwanted in libonnxruntime_providers_cuda.so libonnxruntime_providers_tensorrt.so; do
    # The whole tree, as the other packers do: a provider that landed in a
    # subdirectory (runtimes/linux-x64/native/) was invisible to a root-only test.
    unwanted_found="$(find "$staging" -name "$unwanted")"
    if [[ -n "$unwanted_found" ]]; then
        die "$unwanted is in the archive: ${unwanted_found//$'\n'/, }.
       RemoveOptionalGpuProviders in VibeSuperTonic.Onnx.Ort.csproj is not taking
       effect. The pack is fetched by install-gpu.sh; it must not ship."
    fi
done

# The provider library and libonnxruntime.so are one ORT build split across two
# files. install-gpu.sh downloads the first and the archive ships the second, so
# a version drift between them is a load failure on the user's machine and
# nowhere else — this is the only place both numbers are visible at once.
# awk rather than `sed | head -1`: head exits early, sed takes SIGPIPE, and with
# `set -o pipefail` the assignment inherits 141 — which `set -e` turns into a
# packer that dies with no message on a large enough input file. The same
# construct in install-gpu.sh made its driver check report "no NVIDIA driver" on
# a machine with one.
ort_in_csproj=$(awk -F'"' '/Microsoft.ML.OnnxRuntime.Gpu.Linux" Version=/ { print $4; exit }' \
    "$root/src/VibeSuperTonic.Onnx.Ort/VibeSuperTonic.Onnx.Ort.csproj")
ort_in_script=$(awk -F'"' '/^ORT_VERSION=/ { print $2; exit }' "$staging/install-gpu.sh")
[[ -n "$ort_in_csproj" ]] || die "could not read the ONNX Runtime version from the backend csproj"
if [[ "$ort_in_csproj" != "$ort_in_script" ]]; then
    die "install-gpu.sh fetches ONNX Runtime $ort_in_script but this build links $ort_in_csproj.
       The CUDA provider and libonnxruntime.so are one build in two files."
fi

# AND THE HASH IS FOR THE VERSION BEING FETCHED. A pin is only a pin while it
# belongs to the file it guards, and the natural way to break it is to bump
# ORT_VERSION and leave the hash alone — after which every user's install fails
# on a mismatch after a 227 MB download, and the obvious "fix" is to delete the
# check. Two numbers that must agree, visible in one place, which is the same
# shape as the assertion above.
ort_pin=$(awk -F'"' '/^ORT_SHA512=/ { print $2; exit }' "$staging/install-gpu.sh")
ort_pin_for=$(awk -F'"' '/^ORT_SHA512_FOR=/ { print $2; exit }' "$staging/install-gpu.sh")
[[ "$ort_pin" =~ ^[0-9a-f]{128}$ ]] || die "install-gpu.sh has no usable ORT_SHA512.
       It fetches 227 MB and dlopens it into the daemon; unpinned, TLS is the
       whole defence, and every other download in this product is hash-checked."
[[ "$ort_pin_for" == "$ort_in_script" ]] || die "install-gpu.sh pins a hash for ONNX Runtime
       ${ort_pin_for:-nothing} but fetches $ort_in_script. Re-pin it — the comment in that file
       says how, from nuget.org's own metadata, without downloading the package."

info "no GPU provider in the archive; install-gpu.sh fetches ORT $ort_in_script to match, pinned by SHA-512"

# 4b. The OpenVINO pack is not in the archive either, and its installer is
# honest: same ORT minor as the managed side, wheel pinned by SHA-256 for the
# version it fetches. A separate script so it can be sabotaged in a second
# (build/openvino-pack-sabotage.sh) rather than inside a four-minute pack.
bash "$root/build/check-openvino-pack.sh" "$staging" \
    "$root/src/VibeSuperTonic.Onnx.Ort/VibeSuperTonic.Onnx.Ort.csproj" \
    || die "the OpenVINO pack's installer or its absence from the archive failed its checks"
info "no OpenVINO pack in the archive; install-openvino.sh pinned by SHA-256 and ORT-minor-checked"

# 4c. The WebGPU pack: not in the archive, installer pinned by SHA-256, its
# runtime not older than the managed binding and the pairing re-validated when
# the binding moves, its wheel within the glibc floor, and - behaviourally - the
# installer refuses without libvulkan.so.1 before fetching and refuses a wrong
# download. Sabotaged in a second by build/webgpu-pack-sabotage.sh.
bash "$root/build/check-webgpu-pack.sh" "$staging" \
    "$root/src/VibeSuperTonic.Onnx.Ort/VibeSuperTonic.Onnx.Ort.csproj" \
    || die "the WebGPU pack's installer or its absence from the archive failed its checks"
info "no WebGPU pack in the archive; install-webgpu.sh pinned by SHA-256, glibc-tagged within the floor, refuses without libvulkan"

# --- 5. the glibc floor has not risen ----------------------------------------
#
# WHAT THIS IS ABOUT. A shipped binary runs on any glibc at least as new as the
# highest GLIBC_x.y symbol version it imports. Measured 2026-08-24 across every
# ELF in the composed tree:
#
#     vst-ctl            GLIBC_2.34      <- the floor, and the only local build
#     libonnxruntime.so  GLIBC_2.27
#     libcoreclr.so      GLIBC_2.27
#     everything else    GLIBC_2.17 or lower
#
# So the product's floor is set by ONE 4 MB file. Everything else arrives
# prebuilt from NuGet, built by Microsoft against an old glibc on purpose;
# vst-ctl is NativeAOT, which links here, against whatever this machine has.
# This box has 2.43, and the binary still only asks for 2.34 — the merge of
# libpthread into libc, which is where a modern link lands regardless.
#
# 2.34 means Ubuntu 22.04+, Debian 12+, RHEL 9+, Fedora 35+. Accepted 2026-08-24
# rather than chased into a container: what a lower floor buys is Ubuntu 20.04,
# Debian 11 and RHEL 8, all EOL, at the price of a second build environment for
# one binary.
#
# WHY A GUARD RATHER THAN A NOTE. The floor is a property of the toolchain, not
# of this repository, so it can rise under a distro upgrade with every test still
# green — and the symptom is a user on a supported distro getting "GLIBC_2.39 not
# found" from a binary that ran yesterday. Nothing else here can see that.
command -v objdump >/dev/null 2>&1 || die "objdump is required (binutils) — it is what measures the glibc floor.
       Skipping the check silently would be worse than not having it: the floor
       rises under a toolchain upgrade with every other test still green."

glibc_floor="2.34"
glibc_max=""
while IFS= read -r elf; do
    [[ "$(head -c4 "$elf" | od -An -tx1 | tr -d ' \n')" == "7f454c46" ]] || continue
    # || true: an ELF with no versioned glibc imports (a static binary, a .so
    # with none) gives grep no match, and set -e would end the pack silently
    # before the `continue` below that exists for exactly that case.
    needed=$(objdump -T "$elf" 2>/dev/null | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1 || true)
    [[ -n "$needed" ]] || continue
    if [[ -z "$glibc_max" ]] || [[ "$(printf '%s\n%s\n' "$glibc_max" "$needed" | sort -V | tail -1)" == "$needed" ]]; then
        glibc_max="$needed"
        glibc_worst="$elf"
    fi
done < <(find "$staging" -type f)

# No measurement is not a pass: with objdump returning nothing for every ELF the
# comparison below sorts an empty string under the floor and says "fine".
[[ -n "$glibc_max" ]] || die "no glibc symbol version was measured in any ELF in the tree.
       objdump -T returned nothing for every file, so the floor is unknown, not
       unchanged. vst-ctl alone should report GLIBC_2.34."

if [[ "$(printf '%s\n%s\n' "$glibc_floor" "$glibc_max" | sort -V | tail -1)" != "$glibc_floor" ]]; then
    die "the glibc floor has risen to $glibc_max, needed by ${glibc_worst#$staging/}.
       It was $glibc_floor, which is Ubuntu 22.04+ / Debian 12+ / RHEL 9+. Something
       in the toolchain moved. Either build vst-ctl somewhere older, or raise the
       floor here deliberately and say so in INSTALL.txt — but do not let it move
       on its own."
fi
info "glibc floor $glibc_max (${glibc_worst#$staging/}) — Ubuntu 22.04+, Debian 12+, RHEL 9+"

# ------------------------------------------------------------------- text
step "Writing INSTALL.txt and LICENSE-MODELS.txt…"

cat > "$staging/LICENSE-MODELS.txt" <<'EOF'
The VibeSuperTonic code is MIT licensed. This file is about the NEURAL VOICE
MODELS, which are NOT included in this archive — see also LICENSE-PHONEMIZER.txt
for espeak-ng (GPL-3.0-or-later, bundled in espeak/), LICENSE-POLYG2P.txt for
polyg2p (Apache-2.0, bundled in polyg2p/), and the Voices tab for individual
voice licences.

1. Supertonic (OpenRAIL-M)
   Downloaded on first run directly from Hugging Face, distributed by
   Supertone, Inc. under the OpenRAIL-M license. By accepting the download on
   the first-run screen you agree to Supertone's terms:

     https://huggingface.co/Supertone/supertonic-3

   Verified against pinned SHA-256 hashes in models-manifest.json.

2. Piper & Phonikud voices (per-voice licences + MIT diacritizer)
   Downloaded on demand via piper-voices.json. Each voice carries its own terms
   (most CC0 / permissive; a few NonCommercial), shown before download. Hebrew
   Phonikud voices additionally download the MIT-licensed Phonikud ONNX
   diacritizer on demand.

3. Kokoro 82M (Apache-2.0 + MIT/Apache-2.0 lexicons)
   Downloaded on demand via kokoro-voices.json (onnx-community/Kokoro-82M-v1.0-
   ONNX-timestamped, Apache-2.0). Optional/CJK pronunciation lexicons download
   on demand under Apache-2.0 (hexgrad/misaki) and MIT (mozillazg/pinyin-data,
   phrase-pinyin-data, davidluzgouveia/kanji-data).

4. Phonon 31M Streaming English (Apache-2.0)
   Downloaded on demand via phonon-voices.json (onnx-community/phonon-31m-en-ONNX
   and gradium/phonon-voices, Apache-2.0).

5. BlueTTS V3 Multilingual & Voice Cloning (MIT + OpenRAIL-M vocoder + CC BY 4.0 voices)
   Downloaded on demand via bluetts-voices.json (notmax123/BlueV3-onnx):
     - Acoustic ONNX graphs (text_encoder, duration_predictor_style, vector_estimator)
       and optional voice-cloning encoder (reference_encoder.onnx): MIT
     - Vocoder (vocoder.onnx, fine-tuned from Supertonic-3): BigScience OpenRAIL-M
     - 15 built-in voice style files: CC BY 4.0 (LibriTTS-R)
     - Permissive G2P data (polyg2p_data_nolex/): Apache-2.0 / BSD-2-Clause / MIT
       (CC-BY-SA German/Italian lexicons are strictly excluded)
     - Optional Hebrew G2P model (notmax123/RenikudPlus model_int8.onnx, downloaded
       on demand only when Hebrew BlueTTS is installed): Apache-2.0 weights with
       CC BY 4.0 G2P attribution.

VibeSuperTonic does not redistribute any model weights. Every download is
verified against pinned SHA-256 hashes before use.
EOF

# The phonemiser's licence and the source offer (P5). A SEPARATE FILE from
# LICENSE-MODELS.txt on purpose: they are three different licence axes and
# collapsing them into one page is how a reader concludes the wrong thing about
# all three. The code is MIT, the voices are per-voice terms from their own
# MODEL_CARDs, and the phonemiser is GPL-3.0-or-later.
espeak_commit="$(awk '/^commit / { print $2; exit }' "$staging/espeak/BUILD-INFO")"
espeak_described="$(awk '/^described / { print $2; exit }' "$staging/espeak/BUILD-INFO")"
cat > "$staging/LICENSE-PHONEMIZER.txt" <<EOF
espeak-ng — GPL-3.0-or-later
============================

This archive INCLUDES espeak-ng, in espeak/. It is what turns text into the
phonemes the Piper neural voices were trained on; without it those voices cannot
speak. It is not used by the Supertonic voices.

  version   $espeak_described
  commit    $espeak_commit
  source    https://github.com/espeak-ng/espeak-ng/tree/$espeak_commit
  terms     GNU General Public License v3.0 or later — the full text is in
            espeak/COPYING, and espeak/BUILD-INFO records exactly how it was
            configured.

WHAT THIS MEANS FOR THIS ARCHIVE. espeak-ng is GPL-3.0-or-later, and this
archive distributes it as part of a combined work, so THE ARCHIVE AS A WHOLE is
distributed under GPL-3.0-or-later. VibeSuperTonic's own source code remains
MIT licensed and is unchanged by this — MIT is GPL-compatible, and every source
file keeps its own licence and header. See LICENSE.txt.

Earlier releases — up to and including 0.2.10 — contain no espeak-ng and are
not affected. These terms apply from 0.2.11 onward, the first release to
include it.

THE SOURCE, which is the obligation this file discharges. The library here was
built from that commit UNMODIFIED — build/build-espeak.sh refuses to build a
checkout with local changes, so "the exact source we built" is exactly what the
commit names — and it can be obtained from either of two places, for as long as
this release is offered:

  * the upstream URL above, which resolves to that precise tree, and
  * espeak-ng-$espeak_commit-src.tar.gz, published as an asset on the same
    release page as this archive:
    https://github.com/Hananel-Hazan/VibeSuperTonic/releases

If neither is reachable, open an issue at
https://github.com/Hananel-Hazan/VibeSuperTonic/issues and a copy will be
provided. There is nothing to reproduce beyond that tree: espeak/BUILD-INFO
lists the complete set of configure flags used.

THE VOICES ARE A DIFFERENT QUESTION AGAIN. Neither this licence nor MIT says
anything about them — each Piper voice carries its own terms, shown in the
Voices tab before anything downloads. See LICENSE-MODELS.txt.


Phonikud (Hebrew G2P) — CC BY 4.0 attribution
=============================================

For Hebrew Phonikud voices (phoneme_type "phonikud"), VibeSuperTonic does NOT
invoke espeak-ng. Instead, its built-in pure-C# Hebrew grapheme-to-phoneme
(G2P) converter is adapted and ported to C# from Phonikud by thewh1teagle:

  project   Phonikud by thewh1teagle
  source    https://github.com/thewh1teagle/phonikud
  terms     Creative Commons Attribution 4.0 International (CC BY 4.0)
            https://creativecommons.org/licenses/by/4.0/
  changes   Ported Python G2P rules, lexicon tables, and FST to C#, integrated
            a clean-room MIT Modern Hebrew number speller, and hardened regex
            and Unicode handling.

The accompanying Phonikud ONNX diacritizer model (phonikud-1.0.int8.onnx and
tokenizer.json, ~294 MB, MIT license) is NOT included in this archive; it is
downloaded automatically on demand the first time you install a Hebrew
Phonikud voice, verified by pinned SHA-256 hashes.
EOF

cat > "$staging/INSTALL.txt" <<'EOF'
VibeSuperTonic for Linux — Setup
================================

No runtime to install. All four binaries carry what they need.

  vibesupertonicd     the daemon: holds the warm model, owns the audio device
                      and the tray icon. Long-lived, started on the first
                      hotkey press. Nothing autostarts it
                      unless you ask: ./install.sh --autostart.
  vibesupertonic-ui   the window: Reader, Voices, Tune, Pronunciations, Export,
                      Status, About. It is where a voice is CHOSEN and where
                      settings are written — one writer, so two places cannot
                      disagree about what you picked.
  vst-ctl             the command-line client: speak, stop, pause/resume, rate,
                      seek, render to WAV/MP3/M4A/FLAC, install and remove
                      voices, measure this machine, read the daemon's state. It
                      does not choose the default voice or edit settings.json;
                      the window does that.
  vst-speechd         the Speech Dispatcher output module: lets Orca and other
                      screen readers speak with these voices. Registered with
                      ./speechd-install.sh; not run directly by hand.
  espeak/             the phonemiser the Piper voices need. Not something you
                      install — it is here, and nothing needs configuring.
  polyg2p/            the Apache-2.0 G2P library BlueTTS uses for English,
                      Spanish, Italian, German, and Russian (LICENSE-POLYG2P.txt).


LICENSING, IN ONE PARAGRAPH
---------------------------
VibeSuperTonic's own code is MIT (with CC BY 4.0 attribution for the C# ports
of thewh1teagle/phonikud and RenikudPlus Hebrew G2P — see LICENSE.txt and
LICENSE-PHONEMIZER.txt). This archive also contains espeak-ng (GPL-3.0-or-later,
see LICENSE-PHONEMIZER.txt) and polyg2p (Apache-2.0, see LICENSE-POLYG2P.txt),
so the archive AS A WHOLE is under GPL-3.0-or-later. No voice models are in here
at all: Supertonic downloads on first run under Supertone's OpenRAIL-M terms
(LICENSE-MODELS.txt), Piper voices each carry their own licence, Kokoro 82M and
Phonon 31M download on demand under Apache-2.0, and BlueTTS V3 downloads on
demand (MIT acoustic graphs, OpenRAIL-M vocoder, CC BY 4.0 voices, optional
Apache-2.0 RenikudPlus Hebrew G2P) — all shown in the Voices tab before anything
is downloaded.


UPGRADING? STOP THE DAEMON FIRST
--------------------------------
    ./vst-ctl shutdown

This matters more than it looks. vibesupertonicd is long-lived by design and
Linux will happily let you replace a running executable without complaint. The
result is the new binary on disk, the OLD one still serving every hotkey press,
and `vst-ctl status` truthfully reporting the old version — for as long as that
process lives, which may be a week.

If you have registered the Speech Dispatcher module (./speechd-install.sh), stop
speech-dispatcher too — it holds vst-speechd open for your whole login session,
so an upgrade otherwise leaves the OLD module answering your screen reader:

    pkill -u "$USER" -x speech-dispatch       # it restarts on the next request

(speech-dispatch, not speech-dispatcher: the kernel keeps only the first 15
characters of a process name, and pkill -x with the full name matches nothing.)

install.sh does both for you, and it runs AFTER you extract, which is the half
that matters: anything that spoke while you were extracting will have started a
speech-dispatcher holding the module you just replaced, and stopping it then is
what clears that.

On an AppImage there is no install.sh doing it for you, so stop speech-dispatcher
BOTH BEFORE AND AFTER replacing the image. Skipping the "before" makes the copy
fail outright with "Text file busy", which is the friendly version. Skipping the
"after" is the quiet one: a speech-dispatcher that spawned the module from the
image during the copy is left holding a dead one, and it then answers NOTHING —
not our module, not espeak-ng — until it is restarted. Measured on 2026-08-28,
recovered by stopping it: `pkill -u "$USER" -x speech-dispatch`.

Stop it BEFORE you extract over an existing folder, not after. `shutdown` with
nothing running is a success, so it is always safe to type. The next hotkey
press starts the new daemon by itself.


Install
-------
1. Extract anywhere you like. Everything lives in this folder — models, settings,
   logs — so "installing" is putting the folder where you want it.

2. Run the installer. It stops any running daemon, then registers the eight
   global shortcuts with your desktop:

       ./install.sh

   Supported automatically: Cinnamon/GNOME (gsettings) and KDE Plasma. On other
   desktops it prints exactly what to bind by hand.

       Ctrl+`          speak the selected text, interrupting anything playing
       Ctrl+~          stop
       Ctrl+Alt+`      pause or resume
       Ctrl+Alt+=      10% faster
       Ctrl+Alt+-      10% slower
       Ctrl+Alt+PgDn   next sentence
       Ctrl+Alt+PgUp   previous sentence
       Ctrl+Alt+~      read the clipboard

   (On KDE with a Hebrew layout, Ctrl+; and Ctrl+Alt+; are bound alongside
   Ctrl+` and Ctrl+Alt+`.)

   On KDE the shortcuts load at your NEXT LOGIN. Plasma keeps its shortcut
   service inside the compositor and there is no way to make it re-read its
   configuration that does not risk restarting your desktop.

3. Open the window once to download the models (~380 MB):

       ./vibesupertonic-ui

   The first-run screen carries the model licence and the download. Nothing
   speaks until this is done. See LICENSE-MODELS.txt.

4. Highlight text in any application and press Ctrl+` .


Checking it works
-----------------
    ./vst-ctl status            one line of JSON
    ./vst-ctl config            which folder this instance is actually using
    ./vst-ctl speak "hello"     bypasses the selection entirely
    ./vst-ctl benchmark         measure this machine (~1 min) and use the result

If a hotkey does nothing, the daemon's log is the place to look:

    tail -f data/logs/daemon.log


Other voices, other languages
-----------------------------
The ten Supertonic voices speak 31 languages (each voice speaks all 31). Beyond
Supertonic, VibeSuperTonic offers on-demand downloads for:

  - @PIPER_VOICES@ Piper voices across @PIPER_LANGS@ languages/locales (60 to 115 MB each)
  - @KOKORO_VOICES@ Kokoro 82M timestamped voices across 8 languages (Apache-2.0, 24 kHz)
  - @PHONON_VOICES@ Phonon 31M streaming English voices (Apache-2.0, 24 kHz, low latency)
  - @BLUETTS_VOICES@ BlueTTS V3 voices (44.1 kHz, EN/HE/ES/IT/DE/RU + inline HE/EN code-switching + offline voice cloning)

    ./vst-ctl voices                                 what is installed, and what is offered
    ./vst-ctl voice install <id> --accept-licence    download one (e.g. kokoro:af_heart, phonon:ada, bluetts:adam)
    ./vst-ctl voice install bluetts:hebrew --accept-licence   optional RenikudPlus Hebrew G2P (297 MB)
    ./vst-ctl voice clone <name> <ref.wav> --accept-licence   clone a local 8-10 s WAV clip into a BlueTTS voice
    ./vst-ctl voice remove <id>                      delete one

Or use the Voices tab in the window, which is those same verbs with the licence
in front of them — and which is where you CHOOSE the voice to speak with, since
the window is the only thing that writes that setting.

Each Piper voice states its own terms — most are CC0, some require attribution,
@PIPER_NC_VOICES@ are NonCommercial — and you accept them before any bytes arrive.
They are not the same terms as the Supertonic models and not the same as this
program's.

The phonemiser most Piper voices need is already in this folder (espeak/).
Nothing to install, and no distro package to match. Hebrew Phonikud voices do
not use espeak/; installing your first Hebrew Phonikud voice automatically
downloads the one-time ~294 MB shared Phonikud diacritizer model (MIT) alongside
the voice.


Optional: a voice for your screen reader (Speech Dispatcher)
-----------------------------------------------------------
Orca and anything else that speaks on Linux goes through Speech Dispatcher. This
archive can register itself there as an output module, so VibeSuperTonic becomes
selectable as a synthesizer alongside espeak-ng:

    ./speechd-install.sh

Do the first-run download FIRST — it refuses while there are no voices, because
a synthesizer with nothing to say is worse than one that is not offered.

    ./speechd-install.sh --check     what is configured, and whether it works
    ./speechd-install.sh --remove    put back exactly what was there

WHAT IT CHANGES, because this is the file your screen reader depends on: Speech
Dispatcher offers modules automatically only while its configuration declares
none, so adding one line would otherwise leave you with THIS module and nothing
else. The installer therefore reads what is offered now, writes each of those
back explicitly, and only then adds ours. If you had no personal configuration it
copies the system one first (a personal one REPLACES the system file rather than
adding to it), and if you had one it is backed up beside it before anything is
written. --remove puts the backup back.

It never needs root, never opens a window, and prints what it wrote.

In Orca: Preferences > Voice > Speech system > vibesupertonic.

Accessibility note: the desktop window (vibesupertonic-ui) has no Linux AT-SPI
accessibility tree (Avalonia 11 limitation), so Orca cannot read or navigate its
controls; vst-ctl (CLI) and vst-speechd (Speech Dispatcher) are the accessible
Linux surfaces. Default model speed ceiling is SpeechRate.DefaultCeiling = 1.05f
(~2.1x max speed, clamping Orca SET RATE 100); raise RateClampCeiling in
data/settings.json if you need faster speech.


Optional: use an NVIDIA GPU
---------------------------
    ./install-gpu.sh

Downloads about 3.1 GB — the ONNX Runtime CUDA provider, CUDA and cuDNN — which
is why it is not in this archive. It needs a working NVIDIA driver, which it
checks for before downloading anything.

Measured on an RTX A2000 8GB laptop GPU: the wait before the first word drops
from 802 ms to 77 ms, and synthesis runs about ten times faster than real time
instead of five. Run `./vst-ctl benchmark` afterwards — the sweep measures the
GPU as another row and only picks it if it actually wins.

ON BATTERY THE DAEMON USES THE CPU, deliberately: a discrete GPU is the
difference between a laptop that lasts an afternoon and one that does not, and
the CPU path is fast enough that only the first word arrives later. Set
GpuOnBattery in data/settings.json (or the Tune tab) if you are permanently on a
dock. `./vst-ctl status` says which is in force and why.

    ./install-gpu.sh --remove   puts the machine back on the CPU


Optional: use an Intel GPU (or another vendor's)
------------------------------------------------
    ./install-openvino.sh

For Intel integrated graphics and Arc. Downloads about 64 MB (160 MB unpacked)
from PyPI, checked against a pinned SHA-256: ONNX Runtime with the OpenVINO
provider, OpenVINO and TBB. It also needs the distribution's OpenCL compute
runtime (Debian/Ubuntu: `sudo apt install intel-opencl-icd`); without that the
daemon says no Intel GPU was found and keeps using the CPU.

This has not been measured on Intel hardware by the people who wrote it. Run
`./vst-ctl benchmark` afterwards: the GPU is measured as another row and chosen
only if it actually wins. `./install-openvino.sh --remove` undoes it.

Optional: use an AMD GPU (or any Vulkan GPU)
--------------------------------------------
    ./install-webgpu.sh

For AMD, which has no pack of its own, and for any other GPU with a Vulkan
driver. Downloads about 25 MB (32 MB unpacked) from PyPI, checked against a
pinned SHA-256: ONNX Runtime with the WebGPU provider (Dawn, over Vulkan). It
REFUSES to install without the Vulkan loader, before downloading anything:
Debian/Ubuntu: `sudo apt install libvulkan1 mesa-vulkan-drivers`. With the loader
but no usable GPU the daemon says no adapter was found and keeps using the CPU.

This has not been measured on AMD hardware by the people who wrote it. Run
`./vst-ctl benchmark` afterwards: the GPU is measured as another row and chosen
only if it actually wins. If the CUDA or OpenVINO pack is installed too, it is
used instead and this one sits idle. `./install-webgpu.sh --remove` undoes it.


Optional: keep the provider choice honest
-----------------------------------------
Two helpers, both safe to run on a timer and both silent when there is nothing
to do. Neither is required: the daemon already falls back to the CPU by itself
if the GPU fails while rendering, and stays there until it is restarted.

    ./vst-gpu-guard.sh

A GPU can fail for reasons that have nothing to do with this program. A driver
can put a card into "GPU requires reset", where it still enumerates, still loads
the CUDA provider and still builds a session — and then fails every render. This
notices that, pins Provider=cpu, and puts it back when the card recovers (on a
laptop that usually means after a reboot; nvidia-smi -r answers "Not Supported"
when a display is attached). It leaves a Provider you set by hand alone.

    ./vst-autotune.sh            decide from your own reading
    ./vst-autotune.sh --status   what it has measured so far

`vst-ctl benchmark` sweeps one passage on an idle machine. This watches what the
providers actually cost for the text YOU read, on a machine doing YOUR work, and
pins the faster one when it has enough of both to be worth believing. It has to
alternate to get samples of both, so give it a while:

    */20 * * * * /path/to/vst-autotune.sh -q

Timings come from data/usage-stats.json, which the daemon writes as wall time
over audio duration — the same number the benchmark calls Rtf, so the two files
can be read against each other. Delete it to start over.


Known limits
------------
- Selection capture uses ext-data-control-v1 on a Wayland session, which reads
  both native Wayland clients and anything running through Xwayland, and the X11
  PRIMARY selection on an X11 session. The daemon logs which one it chose.
- GNOME declines to implement ext-data-control on security grounds, so on
  GNOME/Wayland there is no way for a background process to read the selection.
  The daemon says so in one line rather than failing silently.
- A few applications never publish a selection at all — some in-frame document
  viewers. Copy with Ctrl+C first, then press the key.
- Screen lockers and some fullscreen games hold a keyboard grab, and no global
  shortcut fires under one. That is a property of the display server.


Start the daemon at login (optional)
------------------------------------
By default nothing starts the daemon until your first hotkey press, and that
first press waits while the model loads. To have it loaded at every login:

    ./install.sh --autostart

This writes ONE file, ~/.config/autostart/vibesupertonic-daemon.desktop (an XDG
autostart entry, which Plasma, GNOME, Cinnamon and most other desktops run at
login with your session's display and tray). It runs vibesupertonicd --preload.
The cost is the loaded model's memory for the whole session. Plain ./install.sh
never creates it, and re-running plain ./install.sh does not remove it. To stop:
./uninstall.sh, or delete that file. Moving this folder breaks the entry;
run ./install.sh --autostart again from the new place.

Uninstall
---------
    ./uninstall.sh          removes the shortcuts, the launcher entry and the
                            autostart entry
    rm -rf <this folder>    removes everything else, including the models

Nothing is written outside this folder except the desktop shortcut entries and,
only if you asked for it, the autostart entry, which uninstall.sh removes.
EOF

# The voice and language counts come from the catalog that ships, so INSTALL.txt
# cannot go stale when the catalog grows (it said 43 while the catalog had 65).
# python3 is already required by assertion 3b above.
piper_counts="$(python3 -c '
import json, sys
v = json.load(open(sys.argv[1]))["voices"]
nc = sum(1 for e in v if e.get("licence", {}).get("class") == "nc")
kv = len(json.load(open(sys.argv[2]))["voices"])
pv = len(json.load(open(sys.argv[3]))["voices"])
bv = len(json.load(open(sys.argv[4]))["voices"])
print(len(v), len({e["language"]["code"] for e in v}), nc, kv, pv, bv)
' "$staging/piper-voices.json" "$staging/kokoro-voices.json" "$staging/phonon-voices.json" "$staging/bluetts-voices.json")"
read -r piper_n piper_langs piper_nc kokoro_n phonon_n bluetts_n <<<"$piper_counts"
[[ "$piper_n" =~ ^[0-9]+$ && "$piper_langs" =~ ^[0-9]+$ && "$piper_nc" =~ ^[0-9]+$ && "$kokoro_n" =~ ^[0-9]+$ && "$phonon_n" =~ ^[0-9]+$ && "$bluetts_n" =~ ^[0-9]+$ ]] \
    || die "could not count the catalogs' voices for INSTALL.txt (got: $piper_counts)"
sed -i \
    -e "s/@PIPER_VOICES@/$piper_n/" \
    -e "s/@PIPER_LANGS@/$piper_langs/" \
    -e "s/@PIPER_NC_VOICES@/$piper_nc/" \
    -e "s/@KOKORO_VOICES@/$kokoro_n/" \
    -e "s/@PHONON_VOICES@/$phonon_n/" \
    -e "s/@BLUETTS_VOICES@/$bluetts_n/" \
    "$staging/INSTALL.txt"
[[ "$(grep -c -E '@(PIPER|KOKORO|PHONON|BLUETTS)_' "$staging/INSTALL.txt" || true)" == 0 ]] \
    || die "INSTALL.txt still has an unreplaced catalog placeholder"

# ------------------------------------------------------------------ install.sh
#
# Written by the packer rather than kept in build/, because it is a file that
# only makes sense inside a composed release — it assumes the layout around it.
cat > "$staging/install.sh" <<'INSTALLER'
#!/usr/bin/env bash
#
# VibeSuperTonic — install into this folder and bind the global shortcuts.
#
#     ./install.sh [--no-bind] [--autostart]
#
# The product is portable: this folder IS the installation. Nothing is copied
# anywhere. What this script does is stop a daemon that may still be running from
# a previous version of these files, then register the eight hotkeys.

set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
bind=1

# One argument of a desktop entry's Exec=, quoted the way the spec reads it: the
# value is unescaped as a string first (\\ to \), then split with shell-like
# quoting, inside which \ " ` $ need a backslash; % is a field code, so %%. A
# folder whose name holds any of them would otherwise give an entry that runs
# nothing, with no message anywhere. check-autostart.sh drives an ugly path.
exec_arg() {
    printf '"%s"' "$(printf '%s' "$1" | sed -e 's/\\/\\\\\\\\/g' -e 's/["`$]/\\\\&/g' -e 's/%/%%/g')"
}
autostart=0
for arg in "$@"; do
    case "$arg" in
        --no-bind) bind=0 ;;
        --autostart) autostart=1 ;;
        *) echo "unknown option: $arg" >&2; echo "usage: ./install.sh [--no-bind] [--autostart]" >&2; exit 2 ;;
    esac
done

echo "VibeSuperTonic — installing in $here"

# --- stop any daemon running from this folder -------------------------------
#
# BEFORE anything else. Linux lets you replace a running executable, so an
# upgrade leaves the old daemon serving every hotkey press from a binary that no
# longer exists on disk, with `status` truthfully reporting the old version.
#
# Found by /proc/<pid>/exe, never by `pkill -f`. That pattern matches the shell
# running this script as readily as the daemon, and during the port it killed a
# test harness outright and nearly certified a build that did not contain the fix
# it was testing.
stopped=0
for exe in /proc/[0-9]*/exe; do
    target="$(readlink "$exe" 2>/dev/null || true)"
    case "$target" in
        "$here/vibesupertonicd"|"$here/vibesupertonicd "*)
            pid="${exe#/proc/}"; pid="${pid%/exe}"
            echo "  stopping daemon (pid $pid) running from this folder"
            "$here/vst-ctl" shutdown >/dev/null 2>&1 || kill "$pid" 2>/dev/null || true
            stopped=1
            ;;
    esac
done
if (( stopped )); then
    for _ in $(seq 1 50); do
        pgrep -x vibesupertonicd >/dev/null 2>&1 || break
        sleep 0.1
    done
    echo "  daemon stopped"
else
    echo "  no daemon was running from this folder"
fi

# --- and the Speech Dispatcher module, for exactly the same reason -----------
#
# THE DAEMON IS NOT THE ONLY LONG-LIVED PROCESS ANY MORE. If speechd-install.sh
# has been run, speech-dispatcher spawns vst-speechd once per login and holds it
# for the whole session — so an upgrade that stops only the daemon leaves a
# module serving every screen-reader utterance from the binary this install is
# about to replace. Found on 2026-08-28 by upgrading an AppImage install with
# the module registered: `cp` refused with "Text file busy", and forcing it past
# that left a module that died on its next spawn and a screen reader that hung
# on every utterance with no error anywhere.
#
# Stopping speech-dispatcher is safe and undramatic: every client autospawns it
# again on the next request, which is also how the new module gets picked up.
if [[ -f "${XDG_CONFIG_HOME:-$HOME/.config}/speech-dispatcher/speechd.conf" ]] &&
   grep -q "^[[:space:]]*AddModule[[:space:]]\+\"vibesupertonic\"" \
        "${XDG_CONFIG_HOME:-$HOME/.config}/speech-dispatcher/speechd.conf" 2>/dev/null; then
    sd_stopped=0
    for exe in /proc/[0-9]*/exe; do
        target="$(readlink "$exe" 2>/dev/null || true)"
        [[ "${target##*/}" == speech-dispatcher ]] || continue
        pid="${exe#/proc/}"; pid="${pid%/exe}"
        [[ "$(stat -c %u "/proc/$pid" 2>/dev/null || echo -1)" == "$(id -u)" ]] || continue
        kill "$pid" 2>/dev/null && sd_stopped=1
    done
    if (( sd_stopped )); then
        echo "  stopped speech-dispatcher, which was holding the old module"
        echo "  (it starts again by itself on the next thing that speaks)"
    fi
fi

chmod 755 "$here/vibesupertonicd" "$here/vibesupertonic-ui" "$here/vst-ctl" "$here/vst-speechd" 2>/dev/null || true

# --- the hotkeys, and the application-menu entry ----------------------------
#
# On KDE these are the SAME artefact: Plasma binds a key to a command through a
# .desktop file, so vst_bind writes a normal visible launcher carrying the eight
# shortcuts as Desktop Actions. Writing a second entry here would put two
# identical "VibeSuperTonic" items in the menu.
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
if (( bind )); then
    echo
    # shellcheck source=/dev/null
    source "$here/keybindings.sh"
    vst_bind "$here" || echo "  (shortcuts were not bound automatically — see above)"
else
    echo "  --no-bind given; shortcuts not registered"
fi

# The Cinnamon/GNOME path binds through gsettings and writes no launcher, and
# --no-bind writes nothing at all, so the menu entry is added here when it is
# not already there. Idempotent: re-running install.sh never stacks entries,
# and a KDE bind after an earlier --no-bind run removes the entry that run left,
# because the bind's own vibesupertonic.desktop is a menu entry too.
if [[ -e "$apps/vibesupertonic.desktop" ]]; then
    rm -f "$apps/vibesupertonic-ui.desktop"
else
    mkdir -p "$apps"
    # Exec quoted: the desktop-entry spec splits it with shell rules, so an
    # install under a path with a space would otherwise run nothing.
    cat > "$apps/vibesupertonic-ui.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=VibeSuperTonic
Comment=Read selected text aloud
Exec=$(exec_arg "$here/vibesupertonic-ui")
Icon=audio-speakers
Terminal=false
Categories=Utility;Accessibility;
EOF
    echo "  added VibeSuperTonic to the application menu"
fi

# --- opt-in: start the daemon (with the model loaded) at every login ---------
#
# XDG autostart, not a systemd user unit: it needs no systemd, runs inside the
# graphical session (the daemon owns the tray icon and needs DISPLAY or
# WAYLAND_DISPLAY and the session bus, which a user unit does not get on every
# desktop), and it is one file. ONLY with --autostart; a plain install never
# writes it, and uninstall.sh removes it.
autostart_file="${XDG_CONFIG_HOME:-$HOME/.config}/autostart/vibesupertonic-daemon.desktop"
if (( autostart )); then
    mkdir -p "$(dirname "$autostart_file")"
    cat > "$autostart_file" <<EOF
[Desktop Entry]
Type=Application
Name=VibeSuperTonic daemon
Comment=Keeps the voice model loaded so the first hotkey press is instant
Exec=$(exec_arg "$here/vibesupertonicd") --preload
Icon=audio-speakers
Terminal=false
X-GNOME-Autostart-enabled=true
EOF
    echo "  daemon will start at login (--preload): $autostart_file"
fi

cat <<EOF

Done.

Next: open the window once to accept the model licence and download the voices.

    $here/vibesupertonic-ui

Then highlight text anywhere and press Ctrl+\` .
EOF
INSTALLER
chmod 755 "$staging/install.sh"

cat > "$staging/uninstall.sh" <<'UNINSTALLER'
#!/usr/bin/env bash
#
# VibeSuperTonic — remove the desktop integration.
#
# Deletes ONLY what install.sh created outside this folder: the global shortcuts,
# the application-menu entry and the autostart entry. Your models, settings and logs live in this
# folder and are removed by deleting it.

set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

"$here/vst-ctl" shutdown >/dev/null 2>&1 || true

# shellcheck source=/dev/null
source "$here/keybindings.sh"
vst_unbind || true

rm -f "${XDG_DATA_HOME:-$HOME/.local/share}/applications/vibesupertonic-ui.desktop"
echo "removed the application-menu entry"
rm -f "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/vibesupertonic-daemon.desktop"
echo "removed the autostart entry, if there was one"

cat <<EOF

The shortcuts and menu entry are gone. This folder — with your models, settings
and logs — is still here:

    $here

Delete it to remove everything.
EOF
UNINSTALLER
chmod 755 "$staging/uninstall.sh"

# ------------------------------------------------------------------ archive
step "Creating $tarball…"
mkdir -p "$root/dist"
rm -f "$tarball"
tar --owner=0 --group=0 --numeric-owner -czf "$tarball" -C "$root/dist/release-linux" VibeSuperTonic

# --- 6. THE BUDGETS: how big the archive is, and how fast vst-ctl starts ------
#
# A script rather than a block here, for the reason check-speechd-payload.sh is
# one: an assertion inside a four-minute pack can be reasoned about but not
# cheaply BROKEN, and a check nobody has watched fail is not evidence. This one
# runs against any composed tree and any tarball, in a second.
#
# It is the only check that needs the FINISHED archive, so it runs after tar —
# and a tarball that fails it is deleted, because an artifact that exists is an
# artifact somebody can ship.
step "Checking the budgets…"
if ! bash "$root/build/check-budgets.sh" "$staging" "$tarball"; then
    rm -f "$tarball"
    die "the archive did not pass its budgets, and has been deleted so it cannot
       be shipped by accident. The report above says which budget and where the
       bytes are."
fi

size="$(du -h "$tarball" | cut -f1)"
step "Done. $size → $tarball"

# ------------------------------------------------------------------ summary
printf '\n\033[33mLayout:\033[0m\n'
( cd "$staging" && find . -maxdepth 1 -mindepth 1 -printf '%y %10s  %p\n' | sort -k3 )
printf '\n%s files, %s uncompressed\n' \
    "$(find "$staging" -type f | wc -l)" \
    "$(du -sh "$staging" | cut -f1)"
