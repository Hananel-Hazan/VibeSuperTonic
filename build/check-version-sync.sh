#!/usr/bin/env bash
#
# Verify <VstVersion> in Directory.Build.props matches all downstream package
# metadata (AUR PKGBUILD, AUR .SRCINFO, winget manifests, AppStream metainfo).
#
#     bash build/check-version-sync.sh [repo-root]
#
set -euo pipefail

root="${1:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
props="$root/Directory.Build.props"
pkgbuild="$root/build/aur/PKGBUILD"
srcinfo="$root/build/aur/.SRCINFO"
metainfo="$root/build/desktop/io.github.hananel_hazan.VibeSuperTonic.metainfo.xml"

fail=0
bad() { printf 'check-version-sync: %s\n' "$*" >&2; fail=1; }

[[ -f "$props" ]] || { bad "Directory.Build.props missing at $props"; exit 1; }
version="$(awk '/<VstVersion>/ { sub(/.*<VstVersion>/, ""); sub(/<\/VstVersion>.*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$props")"
[[ -n "$version" ]] || { bad "no non-empty <VstVersion> in $props"; exit 1; }

# 1. AUR PKGBUILD
if [[ ! -f "$pkgbuild" ]]; then
    bad "AUR PKGBUILD missing at $pkgbuild"
else
    aur_pkgver="$(awk -F= '/^pkgver=/ { gsub(/[[:space:]]/, "", $2); print $2; exit }' "$pkgbuild")"
    [[ "$aur_pkgver" == "$version" ]] \
        || bad "build/aur/PKGBUILD pkgver='$aur_pkgver' does not match <VstVersion> '$version'"

    if ! awk -v v="$version" '
        BEGIN { ok = 1; in_src = 0 }
        /^(source|noextract|_raw)=/ { in_src = 1 }
        in_src {
            if ($0 ~ /[0-9]+\.[0-9]+\.[0-9]+/ && index($0, v) == 0) {
                print FILENAME ":" NR ": mismatched version in " $0 > "/dev/stderr"
                ok = 0
            }
            if ($0 ~ /\)/ || $0 ~ /^_raw=/) { in_src = 0 }
        }
        END { exit(ok ? 0 : 1) }
    ' "$pkgbuild"; then
        bad "build/aur/PKGBUILD has stale version in source/noextract/_raw"
    fi
fi

# 2. AUR .SRCINFO
if [[ ! -f "$srcinfo" ]]; then
    bad "AUR .SRCINFO missing at $srcinfo"
else
    src_pkgver="$(awk -F= '/^[[:space:]]*pkgver[[:space:]]*=/ { gsub(/[[:space:]]/, "", $2); print $2; exit }' "$srcinfo")"
    [[ "$src_pkgver" == "$version" ]] \
        || bad "build/aur/.SRCINFO pkgver='$src_pkgver' does not match <VstVersion> '$version'"

    src_noextract="$(awk -F= '/^[[:space:]]*noextract[[:space:]]*=/ { gsub(/^[[:space:]]+|[[:space:]]+$/, "", $2); print $2; exit }' "$srcinfo")"
    expected_noextract="VibeSuperTonic-$version-x86_64.AppImage"
    [[ "$src_noextract" == "$expected_noextract" ]] \
        || bad "build/aur/.SRCINFO noextract='$src_noextract' != '$expected_noextract'"

    source_count=0
    while IFS= read -r line; do
        source_count=$((source_count + 1))
        src_val="${line#*=}"
        src_local="${src_val%%::*}"
        src_url="${src_val#*::}"
        if [[ "$src_local" != *"$version"* || "$src_url" != *"$version"* ]]; then
            bad "build/aur/.SRCINFO source line missing version $version in local name or URL: $line"
        fi
    done < <(awk '/^[[:space:]]*source[[:space:]]*=/ { print }' "$srcinfo")
    (( source_count == 5 )) \
        || bad "build/aur/.SRCINFO expected 5 source lines, found $source_count"

    # Also verify PKGBUILD and .SRCINFO sha256sums match each other if both exist.
    if [[ -f "$pkgbuild" ]]; then
        pkg_sums="$(awk '/^sha256sums=\(/ { in_s = 1 } in_s { while (match($0, /[0-9a-f]{64}/)) { print substr($0, RSTART, RLENGTH); $0 = substr($0, RSTART + RLENGTH) } if ($0 ~ /\)/) in_s = 0 }' "$pkgbuild")"
        src_sums="$(awk -F= '/^[[:space:]]*sha256sums[[:space:]]*=/ { gsub(/[[:space:]]/, "", $2); print $2 }' "$srcinfo")"
        [[ "$pkg_sums" == "$src_sums" ]] \
            || bad "build/aur/PKGBUILD and build/aur/.SRCINFO sha256sums do not match"
    fi
fi

# 3. Winget manifests
winget_dir="$root/build/winget/manifests/h/HananelHazan/VibeSuperTonic/$version"
if [[ ! -d "$winget_dir" ]]; then
    bad "winget manifest directory missing for $version: $winget_dir"
else
    for yaml in \
        "$winget_dir/HananelHazan.VibeSuperTonic.yaml" \
        "$winget_dir/HananelHazan.VibeSuperTonic.installer.yaml" \
        "$winget_dir/HananelHazan.VibeSuperTonic.locale.en-US.yaml"; do
        if [[ ! -f "$yaml" ]]; then
            bad "missing winget manifest: $yaml"
            continue
        fi
        pkg_ver="$(awk -F: '/^PackageVersion:/ { gsub(/[[:space:]]/, "", $2); print $2; exit }' "$yaml")"
        [[ "$pkg_ver" == "$version" ]] \
            || bad "$(basename "$yaml") PackageVersion='$pkg_ver' != '$version'"
    done

    installer_yaml="$winget_dir/HananelHazan.VibeSuperTonic.installer.yaml"
    if [[ -f "$installer_yaml" ]]; then
        expected_url="https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v$version/VibeSuperTonic-$version-win.zip"
        inst_url="$(awk '/^[[:space:]]*InstallerUrl:/ { sub(/^[[:space:]]*InstallerUrl:[[:space:]]*/, ""); gsub(/[[:space:]]/, ""); print; exit }' "$installer_yaml")"
        [[ "$inst_url" == "$expected_url" ]] \
            || bad "winget InstallerUrl='$inst_url' != '$expected_url'"
    fi
fi

# 4. AppStream metainfo newest <release version="...">
if [[ ! -f "$metainfo" ]]; then
    bad "metainfo missing at $metainfo"
else
    newest="$(awk 'match($0, /<release [^>]*version="[^"]+"/) && !seen {
                       s = substr($0, RSTART, RLENGTH); sub(/.*version="/, "", s); sub(/".*/, "", s)
                       print s; seen = 1 }' "$metainfo")"
    [[ "$newest" == "$version" ]] \
        || bad "metainfo newest <release> is '$newest', expected '$version'"
fi

if (( fail == 0 )); then
    printf 'ok: version %s synced across Directory.Build.props, AUR, winget, and metainfo\n' "$version"
fi
exit "$fail"
