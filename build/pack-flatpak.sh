#!/usr/bin/env bash
#
# Build the Flatpak.
#
#     bash build/pack-tar.sh -v X.Y.Z && bash build/pack-flatpak.sh -v X.Y.Z [--test-install]
#
# Produces dist/VibeSuperTonic-<version>-x86_64.flatpak, a single-file bundle:
#     flatpak install --user dist/VibeSuperTonic-<version>-x86_64.flatpak
#
#   --test-install      also install the bundle for this user, run the checks
#                       that need a real deployment, and uninstall it. CI does.
#   --manifest-only URL write the tarball manifest, pointing at the tarball as
#                       published at URL, and stop. NOT what Flathub takes: below.
#   --from-source       build Flathub's manifest instead: everything from source,
#                       offline, no tarball needed. Writes ...-source.flatpak.
#   --flathub TAG       write Flathub's submission (manifest, nuget-sources.json,
#                       flathub.json) pinned to TAG's commit, into dist/flathub/,
#                       and stop.
#   --lint              with --from-source: after the build, run Flathub's own
#                       linter (org.flatpak.Builder) on the submission's manifest
#                       and on the built repository. CI's flathub job does.
#
# ---------------------------------------------------------------------------
# THIS SCRIPT PUBLISHES NOTHING, like pack-appimage.sh and pack-snap.sh. The
# manifest's only source is the Linux TARBALL, pinned by SHA-256. This packer
# checks the tree inside that tarball rather than dist/release-linux, because
# the tarball is what the Flatpak installs, and on Flathub it is the only input
# there is.
#
# FLATHUB builds every submission from source, offline, and does not accept one
# that installs a prebuilt archive (checked 2026-09-26). So Flathub gets the
# second manifest, build/flatpak/<id>.source.yml.in: the .NET SDK extension, the
# NuGet packages pinned in build/flatpak/nuget-sources.json, espeak-ng at
# build-espeak.sh's pin, and pack-tar.sh run inside the build. The tree it
# installs is composed and asserted by the same packer as the tarball's, so
# this script's checks after the build apply to both. --from-source builds it
# here (CI's flathub job does), and --flathub TAG writes what to submit.
# ---------------------------------------------------------------------------

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version=""
test_install=0
manifest_url=""
from_source=0
flathub_tag=""
lint=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        -v|--version)    version="${2:-}"; shift 2 ;;
        --test-install)  test_install=1; shift ;;
        --manifest-only) manifest_url="${2:-}"; shift 2
                         [[ "$manifest_url" == https://* ]] || { echo "--manifest-only needs an https:// URL" >&2; exit 64; } ;;
        --from-source)   from_source=1; shift ;;
        --flathub)       flathub_tag="${2:-}"; from_source=1; shift 2
                         [[ -n "$flathub_tag" ]] || { echo "--flathub needs a tag, e.g. v0.2.17" >&2; exit 64; } ;;
        --lint)          lint=1; shift ;;
        -h|--help)
            sed -n '3,22p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 64 ;;
    esac
done

step() { printf '\n\033[36m>>> %s\033[0m\n' "$*"; }
info() { printf '    %s\n' "$*"; }
die()  { printf '\033[31merror: %s\033[0m\n' "$*" >&2; exit 1; }

if [[ -z "$version" ]]; then
    props="$root/Directory.Build.props"
    [[ -f "$props" ]] || die "Directory.Build.props not found at $props"
    version="$(awk '/<VstVersion>/ { sub(/.*<VstVersion>/, ""); sub(/<\/VstVersion>.*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$props")"
    [[ -n "$version" ]] || die "no non-empty <VstVersion> in $props"
    info "version not supplied; using <VstVersion> $version from Directory.Build.props"
fi

app_id="io.github.hananel_hazan.VibeSuperTonic"
tarball="$root/dist/VibeSuperTonic-$version-linux-x64.tar.gz"
work="$root/dist/build-linux/flatpak"
manifest="$work/$app_id.yml"
out="$root/dist/VibeSuperTonic-$version-x86_64.flatpak"

# Git on this checkout, trusted explicitly. CI runs as root in a container over
# a checkout the runner's user owns, and git then refuses every command
# ("dubious ownership", exit 128): the first --lint run died on it before the
# linter started. A command-line safe.directory is honoured, and trusts only
# this path, for this call.
vst_git() { git -c safe.directory="$root" -C "$root" "$@"; }

# The store screenshots, as the metainfo names them, into the array `shots`.
# They point at the release tag, so they resolve only once it is pushed.
vst_screenshots() {
    mapfile -t shots < <(python3 - "$root/build/desktop/$app_id.metainfo.xml" <<'PY'
import sys, xml.etree.ElementTree as ET
for img in ET.parse(sys.argv[1]).getroot().iter("image"):
    print(img.text.strip())
PY
)
    (( ${#shots[@]} > 0 )) || die "the metainfo lists no screenshots; Flathub requires at least one"
}

# shellcheck source=check-composed-tree.sh
source "$root/build/check-composed-tree.sh"

# The export ffmpeg: both manifests build it from build-ffmpeg.sh's pinned
# sources, and install it where FfmpegDetector looks. Before any build, since a
# drifted pin fails a twenty-minute offline build at best.
ffmpeg_version="$(awk -F= '/^FFMPEG_VERSION=/ { v = $2 } END { print v }' "$root/build/build-ffmpeg.sh")"
[[ -n "$ffmpeg_version" ]] || die "no FFMPEG_VERSION= in build/build-ffmpeg.sh"
pins_said="$(bash "$root/build/check-ffmpeg-pins.sh" 2>&1)" || die "the store manifests disagree with build/build-ffmpeg.sh:
       $pins_said"
info "$pins_said"

(( lint )) && [[ -n "$flathub_tag" || $from_source -eq 0 ]] \
    && { echo "--lint goes with --from-source: it lints what that builds" >&2; exit 64; }

if (( from_source )); then
# --------------------------------------------------- the from-source manifest
#
# No tarball: pack-tar.sh runs inside the build, and its assertions with it.
# What can drift here, and is checked before a twenty-minute build:
step "Writing the from-source manifest…"

work="$root/dist/build-flatpak-source"
manifest="$work/$app_id.yml"
out="$root/dist/VibeSuperTonic-$version-x86_64-source.flatpak"
template="$root/build/flatpak/$app_id.source.yml.in"
nuget="$root/build/flatpak/nuget-sources.json"
cargo_sources="$root/build/flatpak/cargo-sources.json"

# THE ESPEAK PIN. build-espeak.sh checks out its PIN inside the build, and the
# manifest supplies the commit. Two copies of one number: when the script's
# moves and the manifest's does not, the offline checkout fails at best.
pin="$(awk -F= '/^PIN=/ { print $2; exit }' "$root/build/build-espeak.sh")"
[[ -n "$pin" ]] || die "no PIN= line in build/build-espeak.sh"
commit="$(awk '/espeak-ng.git/ { want = 1; next } want && /commit:/ { print $2; exit }' "$template")"
[[ "$commit" =~ ^[0-9a-f]{40}$ ]] || die "the manifest's espeak-ng commit is not a full SHA-1: '$commit'"
[[ "$commit" == "$pin"* ]] || die "the manifest builds espeak-ng $commit, but build-espeak.sh pins $pin.
       Put the new pin's full commit in $template."
info "espeak-ng $commit, build-espeak.sh's pin"

# THE POLYG2P PIN AND CARGO SOURCES (Stage 4 BlueTTS V3).
poly_pin="$(awk -F= '/^PIN=/ { print $2; exit }' "$root/build/build-polyg2p.sh")"
[[ "$poly_pin" =~ ^[0-9a-f]{40}$ ]] || die "no 40-hex PIN= line in build/build-polyg2p.sh"
poly_commit="$(awk '/polyg2p.git/ { want = 1; next } want && /commit:/ { print $2; exit }' "$template")"
[[ "$poly_commit" == "$poly_pin" ]] || die "the manifest builds polyg2p '$poly_commit', but build-polyg2p.sh pins $poly_pin.
       Update the polyg2p source in $template."
info "polyg2p $poly_commit, build-polyg2p.sh's pin"

[[ -f "$cargo_sources" ]] || die "no $cargo_sources. Generate it: python3 build/flatpak/gen-cargo-sources.py"
python3 - "$cargo_sources" "$root/build/polyg2p-ffi/Cargo.lock" <<'PY' || die "cargo-sources.json is malformed or drifted from Cargo.lock"
import json, re, sys, tomllib
src = json.load(open(sys.argv[1]))
assert src, "empty"
archives = [s for s in src if s.get("type") == "archive"]
assert archives, "no crate archives"
for s in archives:
    assert s["url"].startswith("https://static.crates.io/crates/"), s
    assert re.fullmatch(r"[0-9a-f]{64}", s["sha256"]), s
    assert s["dest"].startswith("build/polyg2p-ffi/cargo-vendor/"), s
lock = tomllib.loads(open(sys.argv[2], encoding="utf-8").read())
lock_crates = {
    (p["name"], p["version"]): p["checksum"]
    for p in lock.get("package", [])
    if str(p.get("source", "")).startswith("registry+")
}
manifest_crates = {}
for s in archives:
    m = re.fullmatch(r"https://static\.crates\.io/crates/([^/]+)/([^/]+)\.crate", s["url"])
    assert m, f"unexpected crate URL: {s['url']}"
    crate_name, filename = m.group(1), m.group(2)
    assert filename.startswith(f"{crate_name}-"), f"crate filename mismatch: {s['url']}"
    crate_ver = filename[len(crate_name) + 1:]
    manifest_crates[(crate_name, crate_ver)] = s["sha256"]
assert manifest_crates == lock_crates, (
    f"cargo-sources.json drifted from Cargo.lock: "
    f"missing={set(lock_crates) - set(manifest_crates)}, extra={set(manifest_crates) - set(lock_crates)}"
)
print(f"    {len(archives)} Cargo crates, each pinned by SHA-256 and matching Cargo.lock")
PY

# THE PACKAGE LIST. Only a restore inside the SDK can say it is complete (CI's
# flathub job regenerates it and compares); what is checked here is that it
# exists, and pins every package by hash.
[[ -f "$nuget" ]] || die "no $nuget. Generate it: python3 build/flatpak/gen-nuget-sources.py --in-sdk 26.08"
python3 - "$nuget" <<'PY' || die "nuget-sources.json is malformed"
import json, re, sys
src = json.load(open(sys.argv[1]))
assert src, "empty"
for s in src:
    assert s["type"] == "file" and s["url"].startswith("https://api.nuget.org/"), s
    assert re.fullmatch(r"[0-9a-f]{128}", s["sha512"]), s
    assert s["dest"] == "nuget-sources", s
print(f"    {len(src)} NuGet packages, each pinned by SHA-512")
PY

# THE ARCHITECTURES. Flathub builds x86_64 AND aarch64 unless flathub.json says
# otherwise, and this build is x86_64 only: pack-tar.sh publishes linux-x64, and
# the NuGet list pins linux-x64 runtime packs. Without the file, the submission's
# aarch64 build fails and blocks the pull request. If an aarch64 build is ever
# added, this check and the file change together.
flathub_json="$root/build/flatpak/flathub.json"
[[ -f "$flathub_json" ]] || die "no $flathub_json. Flathub would build aarch64 too, and that build cannot succeed."
python3 - "$flathub_json" <<'PY' || die "flathub.json must say {\"only-arches\": [\"x86_64\"]}: this build is linux-x64 only"
import json, sys
d = json.load(open(sys.argv[1]))
assert d.get("only-arches") == ["x86_64"], d
PY
info "flathub.json limits Flathub to x86_64, the one architecture this builds"

if [[ -n "$flathub_tag" ]]; then
    tag_commit="$(vst_git rev-parse --verify -q "$flathub_tag^{commit}")" \
        || die "no tag $flathub_tag here. Tag the release first (.claude/skills/release/SKILL.md), then write the submission."
    app_source="      - type: git
        url: https://github.com/Hananel-Hazan/VibeSuperTonic.git
        tag: $flathub_tag
        commit: $tag_commit"
    work="$root/dist/flathub"
    manifest="$work/$app_id.yml"
else
    # This checkout, as it is. What flatpak-builder must not copy: dist/ (its
    # own state is there too), a local espeak build (the git source goes to
    # that path), and the repository's history.
    app_source="      - type: dir
        path: $root
        skip:
          - dist
          - .git
          - .flatpak-builder
          - build/espeak-out
          - build/ffmpeg-out
          - build/polyg2p-out
          - build/polyg2p-ffi/target"
fi

rm -rf "$work"
mkdir -p "$work"
awk -v src="$app_source" '$0 == "@APP_SOURCE@" { print src; next } { print }' "$template" > "$manifest"
cp "$nuget" "$work/nuget-sources.json"
cp "$cargo_sources" "$work/cargo-sources.json"
cp "$flathub_json" "$work/flathub.json"
if grep -c '@[A-Z_]*@' "$manifest" >/dev/null; then
    die "a placeholder survived in $manifest"
fi
info "$manifest"

if [[ -n "$flathub_tag" ]]; then
    # THE SCREENSHOTS, which Flathub's builders download and mirror, and which
    # --lint cannot check (see there): the metainfo points at tag URLs, so they
    # resolve only once the tag is pushed. An unreachable one drops out of the
    # store listing, and Flathub requires at least one.
    vst_screenshots
    for url in "${shots[@]}"; do
        [[ "$url" == *"/$flathub_tag/"* ]] || die "screenshot $url is not pinned to $flathub_tag.
       Flathub mirrors it at build time; a branch URL can change under the listing."
        curl -fsSL -o /dev/null --retry 2 "$url" || die "screenshot $url does not resolve.
       Push the tag first: git push origin $flathub_tag"
    done
    info "${#shots[@]} screenshots, all at $flathub_tag and all reachable"

    step "Done: Flathub's submission, pinned to $flathub_tag ($tag_commit)."
    info "$manifest"
    info "$work/nuget-sources.json"
    info "$work/cargo-sources.json"
    info "$work/flathub.json"
    info "All four go into the pull request against flathub/flathub's new-pr branch."
    info "The tag must be pushed before Flathub can fetch it."
    exit 0
fi
else
# --------------------------------------------------------------- preconditions
step "Checking the tarball the Flatpak installs…"

[[ -f "$tarball" ]] || die "no tarball at $tarball.
       Run build/pack-tar.sh -v $version first. The Flatpak installs that archive."

rm -rf "$work"
mkdir -p "$work/tree"
tar -xzf "$tarball" -C "$work/tree" || die "could not extract $tarball"
[[ -d "$work/tree/VibeSuperTonic" ]] || die "the tarball has no VibeSuperTonic/ at its top"

vst_check_composed_tree "$work/tree/VibeSuperTonic" "$version"
vst_check_store_metadata "$work/tree/VibeSuperTonic" "$version"
rm -rf "$work/tree"

sha256="$(sha256sum "$tarball" | cut -d' ' -f1)"
info "tarball sha256 $sha256"

# ------------------------------------------------------------------ manifest
step "Writing the manifest…"

if [[ -n "$manifest_url" ]]; then
    location="url: $manifest_url"
else
    location="path: $tarball"
fi
# The export ffmpeg's recipe, which the tarball does not carry, as a file source.
sed -e "s|@TARBALL_LOCATION@|$location|" -e "s|@TARBALL_SHA256@|$sha256|" \
    -e "s|@FFMPEG_RECIPE@|$root/build/build-ffmpeg.sh|" \
    "$root/build/flatpak/$app_id.yml.in" > "$manifest"
if grep -c '@[A-Z_]*@' "$manifest" >/dev/null; then
    die "a placeholder survived in $manifest"
fi
info "$manifest"

if [[ -n "$manifest_url" ]]; then
    cp "$manifest" "$root/dist/$app_id.yml"
    step "Done: the manifest for Flathub."
    info "$root/dist/$app_id.yml"
    info "It pins $manifest_url to sha256 $sha256."
    info "Check that the published file has that hash before submitting."
    exit 0
fi

fi

# --------------------------------------------------------------------- build
step "Building the Flatpak…"

for tool in flatpak flatpak-builder; do
    command -v "$tool" >/dev/null 2>&1 || die "$tool is required and was not found."
done

builddir="$work/build"
repo="$work/repo"
# --disable-rofiles-fuse: containers, CI's included, usually have no FUSE, and
# the build does not need it.
# --state-dir under dist/: the from-source manifest copies this checkout, and a
# state directory inside it would be copied into itself.
flatpak-builder --force-clean --disable-rofiles-fuse --user --install-deps-from=flathub \
    --state-dir="$work/state" --repo="$repo" "$builddir" "$manifest" || die "flatpak-builder failed"

rm -f "$out"
flatpak build-bundle --runtime-repo=https://dl.flathub.org/repo/flathub.flatpakrepo \
    "$repo" "$out" "$app_id" || die "flatpak build-bundle failed"
[[ -f "$out" ]] || die "build-bundle reported success and produced no $out"

# ---------------------------------------------------------------- assertions
step "Checking what came out…"

files="$builddir/files/lib/vibesupertonic"
[[ -x "$files/vibesupertonicd" ]] || die "the build has no /app/lib/vibesupertonic/vibesupertonicd.
       FlatpakPeer and DaemonLaunch both depend on that path."
# X11 for the window, always; fallback-x11 broke 0.2.17 on every Wayland desktop.
bash "$root/build/check-flatpak-sockets.sh" "$builddir/metadata" \
    || die "the Flatpak's display sockets are wrong (above)."
for f in "share/applications/$app_id.desktop" "share/metainfo/$app_id.metainfo.xml" \
         "share/icons/hicolor/256x256/apps/$app_id.png" "bin/vibesupertonic"; do
    [[ -e "$builddir/files/$f" ]] || die "the build has no /app/$f"
done
info "the layout FlatpakPeer expects, and the desktop files the stores read"

# The export ffmpeg is there, beside its LGPL texts. That it RUNS is asked
# inside the sandbox by --test-install: it is built against the runtime, which
# this host's libc may be older than.
for f in ffmpeg/ffmpeg ffmpeg/LICENSE-FFMPEG.txt ffmpeg/COPYING.LGPLv2.1 ffmpeg/COPYING.LAME ffmpeg/BUILD-INFO; do
    [[ -s "$files/$f" ]] || die "the build has no /app/lib/vibesupertonic/$f. Without the ffmpeg
       MP3, AAC and FLAC export are unavailable in the Flatpak; without the
       texts it is distributed without its licence."
done
[[ -x "$files/ffmpeg/ffmpeg" ]] || die "/app/lib/vibesupertonic/ffmpeg/ffmpeg is not executable"
info "the export ffmpeg and its licence texts are at /app/lib/vibesupertonic/ffmpeg"

# THE HOST-SIDE HOTKEY CLIENT. Run from the deployment as the desktop runs it,
# it must find the daemon in the app's shared runtime directory, not in its own.
# If FlatpakPeer failed to read the metadata it would look in
# $XDG_RUNTIME_DIR/vibesupertonic, find nothing, start a SECOND daemon inside the
# sandbox and talk past it. Nothing would report an error. The build directory
# has the same shape as a deployment: files/ beside metadata.
rt="$(mktemp -d)"
said="$(XDG_RUNTIME_DIR="$rt" "$files/vst-ctl" status --no-start 2>&1 || true)"
rm -rf "$rt"
[[ "$said" == *"/app/$app_id/vibesupertonic/ctl.sock"* ]] || die "the host-side vst-ctl did not look in the app's shared runtime directory.
       It said: $said"
info "the host-side vst-ctl looks for the daemon in \$XDG_RUNTIME_DIR/app/$app_id/"

if (( test_install )); then
    step "Installing it, and checking a real deployment…"

    flatpak --user install -y --noninteractive "$out" >/dev/null || die "could not install $out"
    trap 'flatpak --user uninstall -y --noninteractive "$app_id" >/dev/null 2>&1 || true' EXIT

    # Inside: the version, and where the store goes. Asked of the daemon, like
    # every other caller does, because the rule has one owner.
    reported="$(flatpak run --command=/app/lib/vibesupertonic/vibesupertonicd "$app_id" --version 2>/dev/null | tr -d '[:space:]' || true)"
    [[ "$reported" == "$version" ]] || die "the installed daemon reports '$reported', not $version"

    store="$(flatpak run --command=/app/lib/vibesupertonic/vibesupertonicd "$app_id" --print-store 2>/dev/null | tail -1 || true)"
    [[ "$store" == "$HOME/.var/app/$app_id/data/vibesupertonic" ]] || die "the installed daemon puts its store at '$store'.
       Expected $HOME/.var/app/$app_id/data/vibesupertonic. Anywhere under
       /app is read-only, and the first model download would fail."
    info "installed; reports $version; store at ~/.var/app/$app_id/data/vibesupertonic"

    # The module, exactly as the wrapper sandbox-setup.sh writes runs it.
    init="$(printf 'INIT\nQUIT\n' | timeout 60 flatpak run --command=/app/lib/vibesupertonic/vst-speechd "$app_id" 2>/dev/null \
            | awk '/^(299|399) / { last = $0 } END { print last }' || true)"
    [[ "$init" == 299\ * ]] || die "the installed module answered INIT with: ${init:-nothing}"
    info "the module answers INIT inside the sandbox"

    # THE EXPORT FFMPEG, inside the sandbox: FfmpegDetector (through vst-ctl)
    # must choose the bundled one, and it must encode a piped WAV to MP3, AAC
    # and FLAC with the exact export arguments. The check is fed on stdin: the
    # repository is not inside the sandbox.
    formats="$(flatpak run --command=/app/lib/vibesupertonic/vst-ctl "$app_id" --export-formats 2>&1)" \
        || die "inside the Flatpak, vst-ctl --export-formats says a format is unavailable:
       $formats"
    [[ "$formats" == *"/app/lib/vibesupertonic/ffmpeg/ffmpeg (bundled)"* ]] || die "inside the Flatpak, vst-ctl did not choose the bundled ffmpeg:
       $formats"
    said_ffmpeg="$(timeout 120 flatpak run --command=bash "$app_id" -s -- /app/lib/vibesupertonic/ffmpeg "$ffmpeg_version" \
                   < "$root/build/check-ffmpeg-bundle.sh" 2>&1)" \
        || die "the export ffmpeg failed its check inside the sandbox:
       $said_ffmpeg"
    info "inside the sandbox vst-ctl picks the bundled ffmpeg, and it encodes MP3, AAC and FLAC"

    # The real deployment path, which is what sandbox-setup.sh and the hotkey
    # use. It goes through `active`, which the build directory does not have.
    location="$(flatpak --user info --show-location "$app_id")"
    active="$(dirname "$location")/active/files/lib/vibesupertonic"
    [[ -x "$active/vst-ctl" ]] || die "no vst-ctl under the deployment's active link ($active)"
    rt="$(mktemp -d)"
    said="$(XDG_RUNTIME_DIR="$rt" "$active/vst-ctl" status --no-start 2>&1 || true)"
    rm -rf "$rt"
    [[ "$said" == *"/app/$app_id/vibesupertonic/ctl.sock"* ]] || die "from the installed deployment, vst-ctl said: $said"

    # And sandbox-setup.sh, run inside, must refuse to act and print the host
    # command: inside, its writes would land in the sandbox and look like success.
    inside="$(flatpak run --command=sandbox-setup.sh "$app_id" bind 2>&1 || true)"
    [[ "$inside" == *"flatpak info --show-location"* ]] || die "sandbox-setup.sh inside the Flatpak did not print the host command.
       It said: $inside"
    info "the deployment's vst-ctl finds the shared socket; sandbox-setup.sh refuses inside"
fi

# ------------------------------------------------------------ Flathub's linter
#
# What Flathub's CI runs on a submission, and a finding there blocks the pull
# request. Two checks, as Flathub runs them:
#
#   manifest  on the manifest as submitted: git source pinned to a commit, with
#             nuget-sources.json and flathub.json beside it, which is what
#             Flathub lints. Not the one built above, which names this checkout
#             as a `dir` source, a thing only a local build has.
#   repo      on the OSTree repository the build exported: desktop file,
#             metainfo, icons, the ELF architectures, finish-args, size.
#
# Both checks read build/flatpak/lint-exceptions.json, which holds three.
#
# finish-args-contains-both-x11-and-wayland, added 2026-10-16 by the user's
# decision. Flathub wants one display server; this app needs both. The window
# draws only through X11 (Avalonia 11 has no Wayland backend; with
# fallback-x11 it aborted on every Wayland desktop), and the daemon reads the
# selection through Wayland's data-control protocol. A Flathub submission has
# to ask for this exception, with that reason; remove it here once Avalonia
# can draw on Wayland.
#
# The other two are about screenshot MIRRORING,
# which only Flathub's builders do: they copy each screenshot to
# dl.flathub.org/media and commit it to a screenshots/<arch> ref. Outside that
# pipeline the catalogue keeps our own URLs, and the linter says so. Doing the
# mirroring here would mean downloading the screenshots from their tag URLs,
# which do not exist until the release is tagged and pushed. Their reachability
# is checked by --flathub instead, which runs after the push. Nothing else goes
# in that file: a new finding is fixed, or taken to Flathub as an exception
# request, never silenced here. NOT YET OBSERVED: before the tag exists, compose
# drops the screenshots, so neither mirroring check has fired. They are
# expected once the screenshots resolve; if the first post-tag run shows either
# one not firing, take it out of the file.
if (( lint )); then
    step "Running Flathub's linter…"

    lintdir="$work/lint"
    rm -rf "$lintdir"
    mkdir -p "$lintdir"
    head_commit="$(vst_git rev-parse HEAD)"
    lint_source="      - type: git
        url: https://github.com/Hananel-Hazan/VibeSuperTonic.git
        commit: $head_commit"
    awk -v src="$lint_source" '$0 == "@APP_SOURCE@" { print src; next } { print }' "$template" > "$lintdir/$app_id.yml"
    cp "$nuget" "$lintdir/nuget-sources.json"
    cp "$cargo_sources" "$lintdir/cargo-sources.json"
    cp "$flathub_json" "$lintdir/flathub.json"

    flatpak --user install -y --noninteractive flathub org.flatpak.Builder >/dev/null \
        || die "could not install org.flatpak.Builder, which carries Flathub's linter"
    # From inside $lintdir: the manifest check runs flatpak-builder, which makes
    # a .flatpak-builder state directory in its working directory, and the
    # checkout root is not writable from the linter's sandbox (run 6 crashed on
    # exactly that). A crash and a finding both exit non-zero; findings are the
    # JSON with "errors", a crash is a traceback.
    fbl() ( cd "$lintdir" && flatpak run --filesystem="$work" --filesystem="$root/build/flatpak:ro" \
                --command=flatpak-builder-lint org.flatpak.Builder "$@" )

    # THE SCREENSHOTS BEFORE THE TAG. appstreamcli compose drops a screenshot
    # it cannot fetch, and before the release tag is pushed every one of ours
    # is a 404, so the repo check reports appstream-missing-screenshots (run 7,
    # the first time the linter ran). That is the expected state until the
    # push, and ONLY then: so the exception is added for this run alone, and
    # only when every screenshot is pinned to v$version and every one is
    # unreachable. Once the tag is pushed they resolve, the exception is not
    # added, and the finding is back in force. One reachable and one not is a
    # broken URL, and fails.
    exceptions="$lintdir/exceptions.json"
    vst_screenshots
    missing=0
    for url in "${shots[@]}"; do
        [[ "$url" == *"/v$version/"* ]] || die "screenshot $url is not pinned to v$version, the release being built"
        curl -fsSL -o /dev/null --retry 2 "$url" || missing=$((missing + 1))
    done
    if (( missing == 0 )); then
        cp "$root/build/flatpak/lint-exceptions.json" "$exceptions"
        info "screenshots: all ${#shots[@]} reachable at v$version, checked in full"
    elif (( missing == ${#shots[@]} )); then
        python3 - "$root/build/flatpak/lint-exceptions.json" "$exceptions" "$app_id" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
d[sys.argv[3]] = d[sys.argv[3]] + ["appstream-missing-screenshots"]
json.dump(d, open(sys.argv[2], "w"), indent=4)
PY
        info "screenshots: none reachable yet, because v$version is not pushed. UNVERIFIED until it is;"
        info "             --flathub v$version checks them again after the push"
    else
        die "$missing of ${#shots[@]} screenshots do not resolve at v$version, and the rest do: a broken URL"
    fi

    fbl --exceptions --user-exceptions "$exceptions" manifest "$lintdir/$app_id.yml" \
        || die "Flathub's linter did not pass the manifest (above). Findings would block the submission."
    info "manifest: clean, apart from x11-and-wayland (see lint-exceptions.json above)"

    fbl --exceptions --user-exceptions "$exceptions" repo "$repo" \
        || die "Flathub's linter did not pass the built repository (above). Findings would block the submission."
    info "repo: clean, apart from x11-and-wayland and the two screenshot-mirroring findings only Flathub's builders can clear"
fi

size="$(du -h "$out" | cut -f1)"
step "Done."
info "$out"
info "$size"
printf '\n'
printf 'Try it:    flatpak install --user %s\n' "$(basename "$out")"
# shellcheck disable=SC2016  # printed for the user to type, not expanded here
printf 'Hotkeys:   bash "$(flatpak info --show-location %s)/files/lib/vibesupertonic/sandbox-setup.sh" bind\n' "$app_id"
printf 'Flathub:   bash build/pack-flatpak.sh -v %s --flathub v%s   (after tagging)\n' "$version" "$version"
