#!/usr/bin/env bash
#
# Hermetic checks for appimage-speechd.sh against a fake AppImage mount built in
# a scratch directory.
#
#     bash build/check-appimage-speechd.sh [--negative-control]
#
# Nothing here touches the real desktop or ~/.config/speech-dispatcher: every
# home/config directory is redirected, and vibesupertonicd and
# speechd-install.sh are replaced by stubs.
#
# WHAT IT DEFENDS:
#   - `--check` (and `--help` / `-h`) must not create or overwrite
#     `$HOME/.local/bin/vst-speechd`;
#   - normal install creates `$HOME/.local/bin/vst-speechd -> $APPIMAGE`;
#   - `--remove` removes `$HOME/.local/bin/vst-speechd` when speechd-install.sh
#     succeeds;
#   - portable-home mode redirects symlink creation/removal to `$vst_real_home`.

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

red()   { printf '\033[31m%s\033[0m\n' "$*"; }
green() { printf '\033[32m%s\033[0m\n' "$*"; }

run_checks() {
    local script="$1" pack_script="${2:-$root/build/pack-appimage.sh}" t out
    t="$(mktemp -d)"
    # shellcheck disable=SC2064  # expand now: $t is local
    trap "rm -rf '$t'" RETURN

    # 0. AppRun --help in pack-appimage.sh must print the full header (including
    #    the pkill command and closing sentence) without truncating mid-sentence.
    awk '/^cat > "\$appdir\/AppRun" <<'\''APPRUN'\''/{flag=1;next}/^APPRUN$/{flag=0}flag' "$pack_script" > "$t/AppRun"
    chmod 755 "$t/AppRun"
    local help_out
    help_out="$(sh "$t/AppRun" --help 2>&1)" \
        || { red "AppRun --help failed: $help_out"; return 1; }
    [[ "$help_out" == *"pkill -u"* && "$help_out" == *"starts the new daemon by itself."* ]] \
        || { red "AppRun --help is truncated:"; printf '%s\n' "$help_out"; return 1; }
    [[ "$help_out" != *"Kept to POSIX sh"* ]] \
        || { red "AppRun --help leaked internal implementation comment:"; printf '%s\n' "$help_out"; return 1; }

    local home="$t/home" real_home="$t/real-home" app="$t/app" store="$t/store"
    local appimage="$t/VibeSuperTonic-0.3.1-x86_64.AppImage"
    mkdir -p "$home" "$real_home" "$app" "$store"
    touch "$appimage"

    cp "$script" "$app/appimage-speechd.sh"
    printf '#!/bin/sh\necho %s\n' "$store" > "$app/vibesupertonicd"
    chmod 755 "$app/vibesupertonicd"

    cat > "$app/speechd-install.sh" <<'STUB'
#!/usr/bin/env bash
for arg in "$@"; do
    case "$arg" in
        --check|--remove|--no-restart|--force|-h|--help) ;;
        *) echo "unknown argument: $arg" >&2; exit 2 ;;
    esac
done
printf 'MODULE=%s\nSTORE=%s\nSELF=%s\nXDG_CONFIG_HOME=%s\nARGS=%s\n' \
    "$VST_SPEECHD_MODULE" "$VST_SPEECHD_STORE" "$VST_SPEECHD_SELF" "${XDG_CONFIG_HOME:-}" "$*"
STUB
    chmod 755 "$app/speechd-install.sh"

    cat > "$app/appimage-home.sh" <<'HOME_STUB'
vst_resolve_real_home() {
    vst_portable_home="${VST_TEST_PORTABLE_HOME:-}"
    vst_real_home="${VST_TEST_REAL_HOME:-}"
}
HOME_STUB

    local env_base=(env -i PATH="/usr/bin:/bin" HOME="$home" APPIMAGE="$appimage")
    local link="$home/.local/bin/vst-speechd"

    # 1. --check must leave $HOME/.local/bin/vst-speechd absent.
    out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" --check 2>&1)" \
        || { red "--check failed: $out"; return 1; }
    [[ ! -e "$link" && ! -L "$link" ]] \
        || { red "--check created $link; a check must change nothing"; return 1; }
    [[ "$out" == *"MODULE=$link"* && "$out" == *"STORE=$store"* && "$out" == *"ARGS=--check"* ]] \
        || { red "--check passed unexpected environment:"; printf '%s\n' "$out"; return 1; }

    # 2. --help / -h and typo flags (--chekc) must leave $HOME/.local/bin/vst-speechd absent
    #    and must never overwrite an existing symlink.
    for hflag in --help -h; do
        out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" "$hflag" 2>&1)" \
            || { red "$hflag failed: $out"; return 1; }
        [[ ! -e "$link" && ! -L "$link" ]] \
            || { red "$hflag created $link; help must change nothing"; return 1; }
    done

    out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" --chekc 2>&1)" \
        && { red "--chekc unexpectedly succeeded: $out"; return 1; }
    [[ ! -e "$link" && ! -L "$link" ]] \
        || { red "--chekc created $link; unknown flags must change nothing"; return 1; }

    mkdir -p "$(dirname "$link")"
    ln -s "/existing/target" "$link"
    out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" --force --chekc 2>&1)" \
        && { red "--force --chekc unexpectedly succeeded: $out"; return 1; }
    [[ -L "$link" && "$(readlink "$link")" == "/existing/target" ]] \
        || { red "--force --chekc clobbered existing $link"; return 1; }
    rm -f "$link"

    # 3. Normal install creates the symlink pointing at $APPIMAGE.
    out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" 2>&1)" \
        || { red "install failed: $out"; return 1; }
    [[ -L "$link" && "$(readlink "$link")" == "$appimage" ]] \
        || { red "install did not create symlink $link -> $appimage"; return 1; }

    # 4. --remove deletes the symlink.
    out="$("${env_base[@]}" bash "$app/appimage-speechd.sh" --remove 2>&1)" \
        || { red "--remove failed: $out"; return 1; }
    [[ ! -e "$link" && ! -L "$link" ]] \
        || { red "--remove left $link behind"; return 1; }

    # 5. Portable-home redirect: targets $real_home/.local/bin/vst-speechd.
    local real_link="$real_home/.local/bin/vst-speechd"
    local env_port=(env -i PATH="/usr/bin:/bin" HOME="$home" APPIMAGE="$appimage"
                    VST_TEST_PORTABLE_HOME="$appimage.home" VST_TEST_REAL_HOME="$real_home")

    out="$("${env_port[@]}" bash "$app/appimage-speechd.sh" --check 2>&1)" \
        || { red "portable --check failed: $out"; return 1; }
    [[ ! -e "$real_link" && ! -L "$real_link" && ! -e "$link" && ! -L "$link" ]] \
        || { red "portable --check created a symlink"; return 1; }

    out="$("${env_port[@]}" bash "$app/appimage-speechd.sh" 2>&1)" \
        || { red "portable install failed: $out"; return 1; }
    [[ -L "$real_link" && "$(readlink "$real_link")" == "$appimage" ]] \
        || { red "portable install did not create $real_link -> $appimage"; return 1; }
    [[ "$out" == *"XDG_CONFIG_HOME=$real_home/.config"* ]] \
        || { red "portable install did not redirect XDG_CONFIG_HOME:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_port[@]}" bash "$app/appimage-speechd.sh" --remove 2>&1)" \
        || { red "portable --remove failed: $out"; return 1; }
    [[ ! -e "$real_link" && ! -L "$real_link" ]] \
        || { red "portable --remove left $real_link behind"; return 1; }

    return 0
}

if [[ "${1:-}" == --negative-control ]]; then
    sab="$(mktemp -d)"
    # shellcheck disable=SC2064
    trap "rm -rf '$sab'" EXIT
    # shellcheck disable=SC2016
    declare -A breaks=(
        [symlink-on-check]='s/--no-restart|--force)/--no-restart|--force|--check)/'
        [symlink-on-help]='s/--no-restart|--force)/--no-restart|--force|-h|--help)/'
        [symlink-on-typo]='s/\*) *installing=0 ;;/\*) ;;/'
        [keep-symlink-on-remove]='s/if (( removing && rc == 0 )); then/if false; then/'
    )
    for name in "${!breaks[@]}"; do
        sed "${breaks[$name]}" "$root/build/appimage-speechd.sh" > "$sab/appimage-speechd.sh"
        if cmp -s "$sab/appimage-speechd.sh" "$root/build/appimage-speechd.sh"; then
            red "negative control '$name' changed nothing; the sabotage no longer matches the script"
            exit 1
        fi
        if run_checks "$sab/appimage-speechd.sh" "$root/build/pack-appimage.sh" >/dev/null 2>&1; then
            red "negative control '$name' was NOT caught"
            exit 1
        fi
        green "negative control '$name' caught"
    done

    sed "s/sed -n '3,36p'/sed -n '3,25p'/" "$root/build/pack-appimage.sh" > "$sab/pack-appimage.sh"
    if cmp -s "$sab/pack-appimage.sh" "$root/build/pack-appimage.sh"; then
        red "negative control 'apprun-help-truncated' changed nothing; the sabotage no longer matches pack-appimage.sh"
        exit 1
    fi
    if run_checks "$root/build/appimage-speechd.sh" "$sab/pack-appimage.sh" >/dev/null 2>&1; then
        red "negative control 'apprun-help-truncated' was NOT caught"
        exit 1
    fi
    green "negative control 'apprun-help-truncated' caught"
fi

if run_checks "$root/build/appimage-speechd.sh"; then
    green "appimage-speechd.sh: --check, --help, install, --remove, and portable-home redirect all correct"
else
    exit 1
fi
