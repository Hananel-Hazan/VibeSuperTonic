#!/usr/bin/env bash
#
# Build the snap.
#
#     bash build/pack-tar.sh -v X.Y.Z && bash build/pack-snap.sh -v X.Y.Z [--grade stable]
#
# Produces dist/VibeSuperTonic-<version>-amd64.snap.
#
#   --grade devel|stable   devel (the default) cannot be released to the
#                          stable or candidate channels; a release run says stable
#   --destructive-mode     build on this machine rather than in an LXD container.
#                          Only on Ubuntu 24.04 (the core24 base); CI uses it
#   --compose-only         write the snapcraft project and stop, for inspection
#   --check FILE.snap      run only the checks on a snap already built, which is
#                          also how each of them was seen failing
#   --test-install         also install the snap, talk to its daemon under real
#                          confinement, and remove it. Needs root and snapd;
#                          refuses if vibesupertonic is already installed. CI does
#
# ---------------------------------------------------------------------------
# THIS SCRIPT PUBLISHES NOTHING, like pack-appimage.sh. It packages the tree
# build/pack-tar.sh composed at dist/release-linux/VibeSuperTonic, so the
# tarball's assertions are the snap's too, and it re-asks the ones a stale tree
# could break (check-composed-tree.sh). snapcraft only adds the snap metadata and
# the three native libraries the daemon loads. It compiles nothing.
#
# Uploading is not this script's job either. Once the snap name is registered:
#     snapcraft upload --release=edge dist/VibeSuperTonic-<version>-amd64.snap
# ---------------------------------------------------------------------------

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version=""
grade="devel"
destructive=0
compose_only=0
check_only=""
test_install=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        -v|--version)       version="${2:-}"; shift 2 ;;
        --grade)            grade="${2:-}"; shift 2 ;;
        --destructive-mode) destructive=1; shift ;;
        --compose-only)     compose_only=1; shift ;;
        --check)            check_only="${2:-}"; shift 2 ;;
        --test-install)     test_install=1; shift ;;
        -h|--help)
            sed -n '3,19p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 64 ;;
    esac
done

step() { printf '\n\033[36m>>> %s\033[0m\n' "$*"; }
info() { printf '    %s\n' "$*"; }
die()  { printf '\033[31merror: %s\033[0m\n' "$*" >&2; exit 1; }

[[ "$grade" == devel || "$grade" == stable ]] || die "--grade is devel or stable, not '$grade'"

# Same source of truth as every other packer. See pack-tar.sh.
if [[ -z "$version" ]]; then
    props="$root/Directory.Build.props"
    [[ -f "$props" ]] || die "Directory.Build.props not found at $props"
    version="$(awk '/<VstVersion>/ { sub(/.*<VstVersion>/, ""); sub(/<\/VstVersion>.*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$props")"
    [[ -n "$version" ]] || die "no non-empty <VstVersion> in $props"
    info "version not supplied; using <VstVersion> $version from Directory.Build.props"
fi

app_id="io.github.hananel_hazan.VibeSuperTonic"
staging="$root/dist/release-linux/VibeSuperTonic"
project="$root/dist/build-linux/snap"
out="$root/dist/VibeSuperTonic-$version-amd64.snap"

# shellcheck source=check-composed-tree.sh
source "$root/build/check-composed-tree.sh"

# Everything up to a finished .snap, skipped by --check.
compose_and_build() {
    # --------------------------------------------------------------- preconditions
    step "Checking the composed tree…"
    vst_check_composed_tree "$staging" "$version"
    vst_check_store_metadata "$staging" "$version"
    # The export ffmpeg's recipe: the part calls build-ffmpeg.sh and installs
    # where FfmpegDetector looks. (The Flatpak manifests are checked too: one
    # recipe, three manifests.)
    pins_said="$(bash "$root/build/check-ffmpeg-pins.sh" 2>&1)" || die "the store manifests disagree with build/build-ffmpeg.sh:
       $pins_said"
    info "$pins_said"

    # ------------------------------------------------------------------- compose
    step "Composing the snapcraft project…"

    rm -rf "$project"
    mkdir -p "$project/snap/gui" "$project/payload"
    cp -a "$staging/." "$project/payload/"

    # Where snapd and the store look for the desktop entry, the listing and the
    # icon. The tree keeps them in desktop/, which is a tarball's layout, not a
    # desktop's.
    share="$project/payload/usr/share"
    install -Dm644 "$staging/desktop/$app_id.metainfo.xml" "$share/metainfo/$app_id.metainfo.xml"
    install -Dm644 "$staging/desktop/$app_id.png"          "$share/icons/hicolor/256x256/apps/$app_id.png"
    # Icon= as a ${SNAP} path, which snapd expands. A bare theme name would need
    # the host's icon theme to find a file that exists only inside the snap.
    install -d "$share/applications"
    sed "s|^Icon=.*|Icon=\${SNAP}/usr/share/icons/hicolor/256x256/apps/$app_id.png|" \
        "$staging/desktop/$app_id.desktop" > "$share/applications/$app_id.desktop"
    cp "$staging/desktop/$app_id.png" "$project/snap/gui/vibesupertonic.png"

    # A HIDDEN ENTRY FOR EVERY APP THAT CAN OPEN THE WINDOW. The tray opens it
    # under the confinement of whatever started the daemon, usually the bare ctl,
    # and an app with no desktop entry is one `snap routine portal-info` reports
    # as `DesktopFile=.`. xdg-desktop-portal then grants every file chosen in a
    # save or open dialog to an app called "." (xdg-document-portal: "Invalid id
    # ."), the snap sees an empty /run/user/<uid>/doc/<id>, and export fails with
    # "the folder ... does not exist". Revision 12, Kubuntu, 2026-10-15; the same
    # dialog from a menu-opened window was granted to snap.vibesupertonic and
    # worked. No StartupWMClass, so the window still belongs to the real entry.
    for starter in daemon ctl speechd; do
        cat > "$share/applications/vibesupertonic-$starter.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=VibeSuperTonic ($starter)
Comment=Lets the portal recognise VibeSuperTonic when its tray opens the window
Exec=vibesupertonic.$starter
Icon=\${SNAP}/usr/share/icons/hicolor/256x256/apps/$app_id.png
NoDisplay=true
Terminal=false
EOF
    done

    # The export ffmpeg's recipe, as the `ffmpeg` part's source. One script for
    # the snap and both Flatpak manifests; see snapcraft.yaml.in.
    install -Dm755 "$root/build/build-ffmpeg.sh" "$project/ffmpeg-recipe/build-ffmpeg.sh"

    sed -e "s|@VERSION@|$version|g" -e "s|@GRADE@|$grade|g" \
        "$root/build/snap/snapcraft.yaml.in" > "$project/snap/snapcraft.yaml"
    if grep -c '@[A-Z_]*@' "$project/snap/snapcraft.yaml" >/dev/null; then
        die "a placeholder survived in $project/snap/snapcraft.yaml"
    fi
    info "$project"

    if (( compose_only )); then
        step "Composed; not building (--compose-only)."
        exit 0
    fi

    # --------------------------------------------------------------------- build
    step "Building the snap…"

    command -v snapcraft >/dev/null 2>&1 || die "snapcraft is required and was not found.
           sudo snap install snapcraft --classic
           Or run with --compose-only to inspect the project without building."
    command -v unsquashfs >/dev/null 2>&1 || die "unsquashfs is required (squashfs-tools)"

    rm -f "$out"
    mode=()
    (( destructive )) && mode=(--destructive-mode)
    # snapcraft refuses to write outside its project directory, so the snap
    # lands there first and is moved to dist/ after. Found by CI's first run.
    built="$project/$(basename "$out")"
    rm -f "$built"
    (cd "$project" && snapcraft pack "${mode[@]}" --output "$built") || die "snapcraft pack failed"
    [[ -f "$built" ]] && mv -f "$built" "$out"
    [[ -f "$out" ]] || die "snapcraft reported success and produced no $out"
}

if [[ -n "$check_only" ]]; then
    [[ -f "$check_only" ]] || die "no snap at $check_only"
    out="$(cd "$(dirname "$check_only")" && pwd)/$(basename "$check_only")"
    command -v unsquashfs >/dev/null 2>&1 || die "unsquashfs is required (squashfs-tools)"
else
    compose_and_build
fi

# ---------------------------------------------------------------- assertions
step "Checking what came out…"

extract="$root/dist/build-linux/snap-extract"
rm -rf "$extract"
mkdir -p "$(dirname "$extract")"
unsquashfs -q -d "$extract" "$out" >/dev/null || die "unsquashfs could not read $out"

meta="$extract/meta/snap.yaml"
[[ -f "$meta" ]] || die "no meta/snap.yaml in the snap"

# The version snapd and the store will show.
meta_version="$(awk '/^version:/ && !seen { v = $2; gsub(/["'"'"']/, "", v); print v; seen = 1 }' "$meta")"
[[ "$meta_version" == "$version" ]] || die "meta/snap.yaml says version '$meta_version', not $version"

confinement="$(awk '/^confinement:/ && !seen { print $2; seen = 1 }' "$meta")"
[[ "$confinement" == strict ]] || die "confinement is '$confinement'. It must be strict: classic needs a
       manual store review this package does not need. See snapcraft.yaml.in."

# The apps block of snap.yaml, one app per line with its keys, so the next two
# checks can read it without a YAML library the build machine may not have.
apps="$(awk '
    /^apps:/ { inapps = 1; next }
    inapps && /^[^ ]/ { inapps = 0 }
    inapps && /^  [A-Za-z0-9-]+:/ { name = $1; sub(/:$/, "", name); line[name] = ""; order[++n] = name; next }
    inapps && name != "" { line[name] = line[name] " " $0 }
    END { for (i = 1; i <= n; i++) print order[i] ":" line[order[i]] }' "$meta")"

for app in vibesupertonic daemon ctl speechd setup; do
    [[ "$apps" == *"$app:"* ]] || die "the snap has no '$app' app. sandbox-setup.sh binds keys and the
       Speech Dispatcher module to /snap/bin/vibesupertonic.<app>; without it they name nothing."
done

# THE HOTKEY STAYS BARE. An extension or a command-chain on ctl wraps every key
# press in a launcher script. It would still work, so nothing else would ever
# complain, and every press would be slower for the life of the package.
# An awk that reads to the end, not one that exits on the match: an early exit
# in a pipeline is the SIGPIPE shape CLAUDE.md forbids.
ctl_line="$(awk -F: '$1 == "ctl" && !seen { print; seen = 1 }' <<<"$apps")"
[[ -n "$ctl_line" ]] || die "could not read the ctl app out of meta/snap.yaml"
[[ "$ctl_line" != *command-chain* ]] || die "the ctl app has a command-chain:
       $ctl_line
       It runs on every hotkey press. Keep extensions off it (snapcraft.yaml.in)."

# EVERY APP THAT CAN START THE DAEMON CARRIES ITS PLUGS, AND THE WINDOW'S
# (decision 2 in snapcraft.yaml.in), because a process runs under the
# confinement of whatever started it. network-bind is the control socket:
# snapd's seccomp filter refuses listen() without it. unity7 is the tray's
# session bus. And the daemon opens the WINDOW from the tray, so the window's
# plugs, the GNOME extension's among them, have to be on ctl, daemon and
# speechd too: revision 3's window aborted on every tray click without them.
# Read from snap.yaml, as "app plug" pairs, so an extension that adds a plug
# is caught rather than copied.
plug_pairs="$(awk '
    /^apps:/ { inapps = 1; next }
    inapps && /^[^ ]/ { inapps = 0 }
    inapps && /^  [A-Za-z0-9-]+:/ { app = $1; sub(/:$/, "", app); key = ""; next }
    inapps && /^    [A-Za-z0-9_-]+:/ { key = $1; next }
    inapps && key == "plugs:" && /^ *- / { print app, $2 }' "$meta")"
has_plug() { [[ $'\n'"$plug_pairs"$'\n' == *$'\n'"$1 $2"$'\n'* ]]; }
for app in vibesupertonic daemon ctl speechd; do
    for plug in network-bind unity7; do
        has_plug "$app" "$plug" || die "the '$app' app does not plug $plug. A daemon it starts cannot
       $( [[ $plug == network-bind ]] && echo "listen on its control socket (seccomp refuses listen())" || echo "reach the session bus, so it has no tray icon" ).
       See snapcraft.yaml.in."
    done
done
window_plugs="$(awk '$1 == "vibesupertonic" { print $2 }' <<<"$plug_pairs")"
[[ -n "$window_plugs" ]] || die "could not read the window app's plugs out of meta/snap.yaml"
for app in daemon ctl speechd; do
    for plug in $window_plugs; do
        has_plug "$app" "$plug" || die "the '$app' app lacks the window's plug '$plug'. The daemon opens the
       window from the tray, and a daemon '$app' started runs it under '$app''s
       confinement. See decision 2 in snapcraft.yaml.in."
    done
done
# MPRIS2 SLOT ON ALL FOUR DAEMON-STARTING APPS: the daemon inherits whichever
# app launched it (usually bare ctl) and needs slots: mpris to claim
# org.mpris.MediaPlayer2.vibesupertonic on the session bus under strict confinement.
slot_pairs="$(awk '
    /^apps:/ { inapps = 1; next }
    inapps && /^[^ ]/ { inapps = 0 }
    inapps && /^  [A-Za-z0-9-]+:/ { app = $1; sub(/:$/, "", app); key = ""; next }
    inapps && /^    [A-Za-z0-9_-]+:/ { key = $1; next }
    inapps && key == "slots:" && /^ *- / { print app, $2 }' "$meta")"
has_slot() { [[ $'\n'"$slot_pairs"$'\n' == *$'\n'"$1 $2"$'\n'* ]]; }
for app in vibesupertonic daemon ctl speechd; do
    has_slot "$app" "mpris" || die "the '$app' app does not declare slot 'mpris'. A daemon it starts
       cannot claim org.mpris.MediaPlayer2.vibesupertonic on the session bus
       for headphone/media-widget controls. See snapcraft.yaml.in."
done
info "version $version, strict, five apps, ctl is bare, and the daemon's starters carry its plugs, window plugs, and mpris slot"

# AND A DESKTOP ENTRY, hidden, for the same reason: without one, the portal
# grants the tray-opened window's save dialog to an app called "." (see the
# compose step). snapcraft puts an app's entry at meta/gui/<app>.desktop.
for app in daemon ctl speechd; do
    entry="$extract/meta/gui/$app.desktop"
    [[ -f "$entry" ]] || die "the '$app' app has no desktop entry (meta/gui/$app.desktop). A window the
       tray opens under its confinement is one the portal cannot name, so its
       save dialog grants the file to \".\" and export fails. See snapcraft.yaml.in."
    nodisplay="$(grep -c '^NoDisplay=true$' "$entry" || true)"
    [[ "$nodisplay" == 1 ]] || die "meta/gui/$app.desktop is not NoDisplay=true, so it would show in the
       application menu beside the real entry."
done
info "daemon, ctl and speechd each carry a hidden desktop entry"

# NO refresh-mode ON AN APP THAT IS NOT A SERVICE. snapd installs such a snap
# without a word, so --test-install passes, and then the Store refuses the
# upload at schema validation, which is the last step of a publishing run
# (2026-09-27). This is the only place that sees it before then.
refresh_apps="$(awk '
    function flush() { if (app != "" && refresh && !service) print app }
    /^apps:/ { inapps = 1; next }
    inapps && /^[^ ]/ { flush(); app = ""; inapps = 0 }
    inapps && /^  [A-Za-z0-9-]+:/ { flush(); app = $1; sub(/:$/, "", app); refresh = service = 0; next }
    inapps && /^    refresh-mode:/ { refresh = 1 }
    inapps && /^    daemon:/ { service = 1 }
    END { flush() }' "$meta")"
[[ -z "$refresh_apps" ]] || die "refresh-mode on $(echo $refresh_apps): the Store accepts it only on
       services (daemon: apps) and refuses the whole upload. See snapcraft.yaml.in."
info "no refresh-mode for the Store to refuse"

# THE SOUND SERVER, for every app. Without PULSE_SERVER a daemon started by the
# bare ctl looks for PulseAudio under the snap's own XDG_RUNTIME_DIR, finds
# nothing, and every hotkey press is refused with "no audio device available"
# (revision 3). Only the window's desktop-launch sets it otherwise.
pulse="$(awk '/^environment:/ { env = 1; next } env && /^[^ ]/ { env = 0 }
              env && /^  PULSE_SERVER:/ && !seen { sub(/^  PULSE_SERVER: */, ""); gsub(/["'"'"']/, ""); print; seen = 1 }' "$meta")"
[[ "$pulse" == 'unix:/run/user/$SNAP_UID/pulse/native' ]] || die "meta/snap.yaml sets PULSE_SERVER to '${pulse:-nothing}', not
       unix:/run/user/\$SNAP_UID/pulse/native. A daemon the hotkey starts cannot play
       a sound without it. See snapcraft.yaml.in."
info "every app is pointed at the host's sound server"

# Assertions 3 and 4 again, on the finished snap: snapcraft's stage-packages are
# the one thing here that could drag something in.
found="$(find "$extract/models" -type f -print -quit 2>/dev/null || true)"
[[ -z "$found" ]] || die "the snap contains model files ($found)"
found="$(find "$extract" -name 'libonnxruntime_providers_cuda.so' -print -quit)"
[[ -z "$found" ]] || die "the snap contains libonnxruntime_providers_cuda.so"

# The daemon's native libraries, where the top-level LD_LIBRARY_PATH says.
# Without them the daemon starts, cannot open the audio device, and speaks to
# nobody.
for lib in libpulse.so.0 libX11.so.6 libwayland-client.so.0; do
    [[ -e "$extract/lib/native/$lib" ]] || die "$lib is not in the snap's lib/native.
       The daemon loads it by name; see the native-libs part. Staged into
       usr/lib instead, the GNOME extension's gpu cleanup deletes it."
done
info "no models, no CUDA provider, and the daemon's three libraries are staged"

# The binaries as packed, and the module's INIT. It answers 399 when espeak/ did
# not land beside it, which is the one thing this repackaging could break.
for binary in vibesupertonicd vst-ctl vst-speechd; do
    reported="$("$extract/$binary" --version 2>/dev/null | tr -d '[:space:]' || true)"
    [[ "$reported" == "$version" ]] || die "$binary inside the snap reports '$reported', not $version"
done
init="$(printf 'INIT\nQUIT\n' | timeout 30 "$extract/vst-speechd" 2>/dev/null | awk '/^(299|399) / { last = $0 } END { print last }' || true)"
[[ "$init" == 299\ * ]] || die "the module inside the snap answered INIT with: ${init:-nothing}"
info "binaries report $version; the module answers INIT"

# THE EXPORT FFMPEG, as packed: where FfmpegDetector looks ($SNAP/ffmpeg), its
# LGPL texts beside it, the pinned version, libmp3lame, aac and flac, and a
# piped WAV encoding to all three with the exact export arguments. Without it
# the Export tab offers WAV only, which nothing else here would notice.
ffmpeg_version="$(awk -F= '/^FFMPEG_VERSION=/ { v = $2 } END { print v }' "$root/build/build-ffmpeg.sh")"
said_ffmpeg="$(bash "$root/build/check-ffmpeg-bundle.sh" "$extract/ffmpeg" "$ffmpeg_version" 2>&1)" \
    || die "the snap's export ffmpeg failed its check:
       $said_ffmpeg"
info "export ffmpeg: ${said_ffmpeg#ok: }"

rm -rf "$extract"

# ------------------------------------------------------------ under snapd
#
# EVERYTHING ABOVE RUNS THE SNAP'S FILES OUTSIDE ITS CONFINEMENT, which is how
# revision 1 shipped a daemon that could not start: seccomp refused listen()
# (no network-bind plug), so it aborted 1.7 s after every hotkey
# press, and every check here passed. Found by the first person to install it
# (2026-09-25). This section is the check that would have caught it: install the
# snap, start the daemon the way a hotkey does, and make it answer.
if (( test_install )); then
    step "Installing it, and talking to its daemon under confinement…"

    [[ $EUID -eq 0 ]] || die "--test-install installs a snap, so it needs root (sudo)."
    command -v snap >/dev/null 2>&1 || die "--test-install needs snapd, and there is no snap command."
    if snap list vibesupertonic >/dev/null 2>&1; then
        die "vibesupertonic is already installed here, and --test-install would replace
       and then remove it. Remove it first, or run this on a machine without it."
    fi

    snap install --dangerous "$out" >/dev/null || die "snap install --dangerous $out failed"
    trap 'snap remove --purge vibesupertonic >/dev/null 2>&1 || true' EXIT

    # As the person who ran sudo, not as root: the store, the socket and the
    # confinement are all per user, and root's are not the ones a user gets.
    user="${SUDO_USER:-root}"
    user_home="$(getent passwd "$user" | cut -d: -f6)"
    as_user=(sudo -u "$user" -H env HOME="$user_home")

    said="$("${as_user[@]}" timeout 90 snap run vibesupertonic.ctl status 2>&1 || true)"
    if [[ "$said" != *"\"Version\":\"$version\""* ]]; then
        # Say WHY, here, rather than telling somebody to go and find out. The
        # daemon run in the foreground prints its own exception, and the kernel
        # log names what AppArmor or seccomp refused. Both read to the end
        # (tail, not head): no early-exiting consumer in a pipeline.
        printf '    the daemon in the foreground said:\n' >&2
        "${as_user[@]}" timeout 30 snap run vibesupertonic.daemon 2>&1 | tail -25 | sed 's/^/      | /' >&2 || true
        printf '    the sandbox refused:\n' >&2
        journalctl -k --since "-10min" --no-pager 2>/dev/null \
            | grep -E 'apparmor="DENIED".*snap\.vibesupertonic|type=1326.*vibesupertonic' \
            | tail -25 | sed 's/^/      | /' >&2 || true
        die "the daemon did not answer under confinement. vst-ctl said:
       $said"
    fi
    info "the hotkey client started the daemon under confinement, and it answered $version"

    config="$("${as_user[@]}" timeout 30 snap run vibesupertonic.ctl config 2>&1 || true)"
    [[ "$config" == *"\"StoreRoot\":\"$user_home/snap/vibesupertonic/common\""* ]] || die "the daemon's store is not ~/snap/vibesupertonic/common. config said:
       $config"
    info "its store is ~/snap/vibesupertonic/common"

    # And snapd expands it: an unexpanded $SNAP_UID would be the same silence.
    uid="$(id -u "$user")"
    said_pulse="$("${as_user[@]}" timeout 30 snap run --shell vibesupertonic.ctl -c 'printf %s "$PULSE_SERVER"' 2>&1 || true)"
    [[ "$said_pulse" == "unix:/run/user/$uid/pulse/native" ]] || die "inside the snap, ctl sees PULSE_SERVER='$said_pulse', not
       unix:/run/user/$uid/pulse/native, so the daemon it starts cannot play a sound."
    info "ctl, and so the daemon it starts, sees PULSE_SERVER=$said_pulse"

    init="$(printf 'INIT\nQUIT\n' | "${as_user[@]}" timeout 60 snap run vibesupertonic.speechd 2>/dev/null \
            | awk '/^(299|399) / { last = $0 } END { print last }' || true)"
    [[ "$init" == 299\ * ]] || die "the Speech Dispatcher module under confinement answered INIT with: ${init:-nothing}"

    # THE EXPORT FFMPEG UNDER CONFINEMENT. Two questions the unpacked snap above
    # cannot answer: does the code (FfmpegDetector, through vst-ctl) find the
    # bundled one when it runs inside the snap, and may a confined process
    # execute it and encode? The check script is fed on stdin, because the
    # repository is not inside the snap.
    formats="$("${as_user[@]}" timeout 60 snap run vibesupertonic.ctl --export-formats 2>&1)" \
        || die "inside the snap, vst-ctl --export-formats says a format is unavailable:
       $formats"
    [[ "$formats" == *"/snap/vibesupertonic/"*"/ffmpeg/ffmpeg (bundled)"* ]] || die "inside the snap, vst-ctl did not choose the bundled ffmpeg:
       $formats"
    said_ffmpeg="$("${as_user[@]}" timeout 120 snap run --shell vibesupertonic.ctl \
                     -c 'exec bash -s -- "$SNAP/ffmpeg" "$1"' vst "$ffmpeg_version" \
                     < "$root/build/check-ffmpeg-bundle.sh" 2>&1)" \
        || die "the export ffmpeg failed its check under confinement:
       $said_ffmpeg"
    info "under confinement vst-ctl picks the bundled ffmpeg, and it encodes MP3, AAC and FLAC"

    # WHAT THE PORTAL WILL CALL EACH STARTER, asked of snapd the way
    # xdg-desktop-portal asks it: `snap routine portal-info <pid>` for a process
    # running under that app's confinement. `DesktopFile=.` is revision 12's
    # export failure (a tray-opened window's file granted to "."), and the
    # meta/gui check above cannot tell whether snapd installed the entry.
    for app in daemon ctl speechd; do
        "${as_user[@]}" timeout 30 snap run --shell "vibesupertonic.$app" -c 'exec sleep 20' >/dev/null 2>&1 &
        sleeper=$!
        info_said=""
        for _ in $(seq 50); do
            # A sleep whose confinement is this app's, found by its AppArmor label.
            pid=""
            for candidate in $(pgrep -x sleep || true); do
                label="$(cat "/proc/$candidate/attr/current" 2>/dev/null || true)"
                [[ "$label" == "snap.vibesupertonic.$app "* ]] && pid="$candidate"
            done
            if [[ -n "$pid" ]]; then info_said="$(snap routine portal-info "$pid" 2>&1 || true)"; break; fi
            sleep 0.2
        done
        kill "$sleeper" 2>/dev/null || true
        [[ -n "$pid" ]] && kill "$pid" 2>/dev/null || true
        wait "$sleeper" 2>/dev/null || true
        [[ "$info_said" == *"DesktopFile=vibesupertonic_$app.desktop"* ]] || die "snap routine portal-info for the '$app' app does not name its entry:
       ${info_said:-no process found under snap.vibesupertonic.$app}
       The portal would grant a tray-opened window's save dialog to \".\"."
    done
    info "the portal can name daemon, ctl and speechd (DesktopFile=vibesupertonic_<app>.desktop)"

    inside="$("${as_user[@]}" timeout 30 snap run vibesupertonic.setup bind 2>&1 || true)"
    [[ "$inside" == *"Run this in a terminal"* ]] || die "vibesupertonic.setup did not refuse inside the snap. It said:
       $inside"
    info "the module answers INIT, and the setup app refuses inside the sandbox"

    # SPEECH-DISPATCHER STARTING THE MODULE ITSELF, which is not the same as the
    # INIT above: on revision 2 the module answered INIT by hand and yet, once
    # declared, speech-dispatcher hung and offered nothing, espeak-ng included.
    # A private speech-dispatcher; see check-snap-speechd.sh, which a desktop
    # with the snap installed can run too.
    if command -v speech-dispatcher >/dev/null 2>&1 && command -v spd-say >/dev/null 2>&1; then
        # XDG_RUNTIME_DIR, which sudo drops, so systemctl --user can find this
        # user's manager when there is one (CI starts one with enable-linger).
        "${as_user[@]}" XDG_RUNTIME_DIR="/run/user/$(id -u "$user")" \
            bash "$root/build/check-snap-speechd.sh" >&2 \
            || die "speech-dispatcher could not load the snap's module (above). A user who ran
       sandbox-setup.sh speechd-install would lose every voice."
        info "a private speech-dispatcher loads the module and keeps what it offered before"
    else
        info "NOT CHECKED: speech-dispatcher loading the module (no speech-dispatcher here; CI installs it)"
    fi

    # THE TRAY, which needs the session bus, which confinement can refuse
    # outright: revision 2's daemon reported "ConnectException: Permission
    # denied" on a real desktop. There is no tray host here, so the right answer
    # is "nothing on the session bus implements" the watcher; anything about
    # connecting means the plug is missing. A bus of our own at the path a
    # desktop session uses, since that is the path snapd's rules name.
    "${as_user[@]}" timeout 30 snap run vibesupertonic.ctl shutdown >/dev/null 2>&1 || true
    uid="$(id -u "$user")"
    bus="/run/user/$uid/bus"
    bus_pid=""
    if [[ -d "/run/user/$uid" ]] && command -v dbus-daemon >/dev/null 2>&1; then
        if [[ ! -S "$bus" ]]; then
            bus_pid="$("${as_user[@]}" dbus-daemon --session --address="unix:path=$bus" --fork --print-pid 2>/dev/null || true)"
        fi
        for _ in $(seq 20); do [[ -S "$bus" ]] && break; sleep 0.1; done
        # The first status starts the daemon; the tray registers in the
        # background after that, so ask until it has an answer.
        tray="not started"
        for _ in $(seq 20); do
            said="$("${as_user[@]}" DBUS_SESSION_BUS_ADDRESS="unix:path=$bus" timeout 60 snap run vibesupertonic.ctl status 2>&1 || true)"
            tray="$(awk 'match($0, /"Tray":"[^"]*"/) && !seen { print substr($0, RSTART + 8, RLENGTH - 9); seen = 1 }' <<<"$said")"
            [[ "$tray" == "not started" ]] || break
            sleep 0.5
        done
        "${as_user[@]}" timeout 30 snap run vibesupertonic.ctl shutdown >/dev/null 2>&1 || true
        [[ -n "$bus_pid" ]] && kill "$bus_pid" 2>/dev/null || true
        [[ "$tray" == registered* || "$tray" == *"nothing on the session bus implements"* ]] || die "the daemon's tray under confinement said: ${tray:-nothing}
       With a session bus and no tray host it should say that nothing implements
       the watcher. See unity7 in snapcraft.yaml.in."
        info "the daemon reaches the session bus: $tray"
        mpris_slot="$(snap connections vibesupertonic 2>/dev/null | awk '$1 == "mpris" { print $0 }' || true)"
        [[ -n "$mpris_slot" ]] || die "snap connections vibesupertonic does not expose the mpris slot."
        info "snap exposes the mpris slot for headphone/media-widget controls"
    else
        info "NOT CHECKED: the tray (no /run/user/$uid or no dbus-daemon here)"
    fi

    # THE WINDOW, OPENED THE WAY THE TRAY OPENS IT. Revision 3's daemon ran
    # $SNAP/vibesupertonic-ui directly, inside the confinement of the bare ctl
    # that had started it, and the window aborted on every tray click:
    # libfontconfig.so.1 missing, because only the window app's own command
    # chain puts the GNOME runtime on the path. So: ask the daemon what it would
    # run (--window-command, the code the tray uses, not a copy of it), run that
    # inside ctl's confinement on a virtual display, and require it to be alive
    # 10 s later. The bare binary in the same place must NOT be, or this check
    # cannot tell the two apart. Xvfb with -ac, because a snap has its own /tmp
    # and could not read an Xauthority file in the host's.
    if command -v Xvfb >/dev/null 2>&1; then
        display=":$((90 + RANDOM % 9))"
        "${as_user[@]}" Xvfb "$display" -ac -nolisten tcp >/dev/null 2>&1 &
        xvfb_pid=$!
        for _ in $(seq 50); do [[ -e "/tmp/.X11-unix/X${display#:}" ]] && break; sleep 0.1; done
        window_cmd="$("${as_user[@]}" timeout 30 snap run --shell vibesupertonic.ctl -c '"$SNAP/vibesupertonicd" --window-command' 2>&1)" \
            || { kill "$xvfb_pid" 2>/dev/null || true; die "vibesupertonicd --window-command failed inside the snap: $window_cmd"; }
        mapfile -t window_argv <<<"$window_cmd"
        in_ctl() { "${as_user[@]}" DISPLAY="$display" timeout 10 snap run --shell vibesupertonic.ctl -c 'exec "$@"' vst "$@" 2>&1; }
        chained_rc=0; chained_out="$(in_ctl "${window_argv[@]}")" || chained_rc=$?
        bare_rc=0; bare_out="$(in_ctl /snap/vibesupertonic/current/vibesupertonic-ui)" || bare_rc=$?
        "${as_user[@]}" timeout 30 snap run vibesupertonic.ctl shutdown >/dev/null 2>&1 || true
        kill "$xvfb_pid" 2>/dev/null || true
        if (( chained_rc != 124 )); then
            printf '    the window, as the tray starts it (%s), said:\n' "${window_argv[*]}" >&2
            tail -25 <<<"$chained_out" | sed 's/^/      | /' >&2
            die "the window did not stay up when opened the way the tray opens it (exit $chained_rc)."
        fi
        if (( bare_rc == 124 )); then
            die "the bare window ALSO stayed up inside ctl's confinement, so this check cannot tell
       a correct launch from revision 3's. Something about this machine differs from a desktop."
        fi
        info "the window opens as the tray opens it (${window_argv[*]##*/}), and the bare binary does not (exit $bare_rc)"
    else
        info "NOT CHECKED: opening the window from the daemon (no Xvfb here; CI installs it)"
    fi
fi

size="$(du -h "$out" | cut -f1)"
step "Done."
info "$out"
info "$size"
printf '\n'
printf 'Try it:    sudo snap install --dangerous %s\n' "$(basename "$out")"
printf 'Hotkeys:   bash /snap/vibesupertonic/current/sandbox-setup.sh bind\n'
printf 'Publish:   snapcraft upload --release=edge %s\n' "$(basename "$out")"
