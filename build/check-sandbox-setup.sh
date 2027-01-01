#!/usr/bin/env bash
#
# Hermetic checks for sandbox-setup.sh, against a fake snap mount and a fake
# Flatpak installation built in a scratch directory.
#
#     bash build/check-sandbox-setup.sh [--negative-control]
#
# Nothing here touches the real desktop: every home, config and data directory
# is redirected, keybindings.sh runs with VST_KB_DRY_RUN=1, and speechd-install.sh
# is replaced by a stub that prints what it was handed. That is the adapter's
# whole job — handing over the right commands — and speechd-install.sh itself
# has its own harness in spike/speechd-s4-install/.
#
# WHAT IT DEFENDS, each silent when wrong:
#   - a snap hotkey that names the revision directory, or the file in the mount
#     rather than /snap/bin/<name>.ctl, works until the next refresh or never;
#   - a Flatpak hotkey that names the commit directory `flatpak info` prints
#     stops working at the next update;
#   - a Speech Dispatcher module command with an argument, or the wrong one,
#     leaves a module speechd lists and never runs;
#   - run inside a sandbox, the script must write nothing: its writes would land
#     in the sandbox's private home and look like success.
#
# --negative-control breaks the script three ways first, and requires each
# break to be caught, before the real result counts. That is the project's
# rule: a check never seen failing is not evidence.

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_id="io.github.hananel_hazan.VibeSuperTonic"

red()   { printf '\033[31m%s\033[0m\n' "$*"; }
green() { printf '\033[32m%s\033[0m\n' "$*"; }

# One run of every check against a given copy of sandbox-setup.sh (and optional
# copy of keybindings.sh). Prints the first failure and returns 1, or returns 0.
run_checks() {
    local script="$1" kb_script="${2:-$root/build/keybindings.sh}" t out
    t="$(mktemp -d)"
    # shellcheck disable=SC2064  # expand now: $t is local
    trap "rm -rf '$t'" RETURN

    local home="$t/home" bin="$t/bin"
    mkdir -p "$home" "$bin"
    # No-op KDE tools, so the KDE backend can run its dry run without Plasma.
    for tool in kwriteconfig6 kreadconfig6; do
        printf '#!/bin/sh\nexit 0\n' > "$bin/$tool"; chmod 755 "$bin/$tool"
    done

    # Everything a package ships beside sandbox-setup.sh that it uses.
    populate() {
        local dir="$1"
        mkdir -p "$dir"
        cp "$script" "$dir/sandbox-setup.sh"
        cp "$kb_script" "$dir/keybindings.sh"
        printf '#!/bin/sh\nexit 0\n' > "$dir/vst-ctl"; chmod 755 "$dir/vst-ctl"
        cat > "$dir/speechd-install.sh" <<'STUB'
#!/usr/bin/env bash
for arg in "$@"; do
    case "$arg" in
        --check|--remove|--no-restart|--force|-h|--help) ;;
        *) echo "unknown argument: $arg" >&2; exit 2 ;;
    esac
done
printf 'MODULE=%s\nSTORE=%s\nSELF=%s\nARGS=%s\n' \
    "$VST_SPEECHD_MODULE" "$VST_SPEECHD_STORE" "$VST_SPEECHD_SELF" "$*"
STUB
    }

    local env_base=(env -i PATH="$bin:/usr/bin:/bin" HOME="$home"
                    XDG_CONFIG_HOME="$home/.config" XDG_DATA_HOME="$home/.local/share"
                    VST_KB_DRY_RUN=1 VST_KB_BACKEND=kde)

    # ---------------------------------------------------------------- snap
    local snap="$t/snap" rev="$t/snap/vibesupertonic/x5"
    populate "$rev"
    ln -s x5 "$snap/vibesupertonic/current"
    mkdir -p "$snap/bin"
    for app in vibesupertonic vibesupertonic.ctl vibesupertonic.speechd; do
        printf '#!/bin/sh\nexit 0\n' > "$snap/bin/$app"; chmod 755 "$snap/bin/$app"
    done
    printf '#!/bin/sh\necho %s\n' "$home/snap/vibesupertonic/common" > "$snap/bin/vibesupertonic.daemon"
    chmod 755 "$snap/bin/vibesupertonic.daemon"

    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" bash "$rev/sandbox-setup.sh" bind 2>&1)" \
        || { red "snap: bind failed: $out"; return 1; }
    [[ "$out" == *"Exec=$snap/bin/vibesupertonic.ctl read"* ]] \
        || { red "snap: the hotkey does not run /snap/bin/<name>.ctl:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"Exec=$snap/bin/vibesupertonic"$'\n'* ]] \
        || { red "snap: the menu entry does not open /snap/bin/<name>:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" != *"/x5/"* ]] \
        || { red "snap: a command names the revision directory, which the next refresh removes:"; printf '%s\n' "$out"; return 1; }
    # The snap ships its own menu entry, so ours only carries the keys. Visible,
    # it is a duplicate that invites deleting it, and the hotkeys with it.
    [[ "$out" == *"| NoDisplay=true"$'\n'* ]] \
        || { red "snap: the entry carrying the keys is visible beside the snap's own:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" bash "$rev/sandbox-setup.sh" speechd-install 2>&1)" \
        || { red "snap: speechd-install failed: $out"; return 1; }
    [[ "$out" == *"MODULE=$snap/bin/vibesupertonic.speechd"$'\n'* ]] \
        || { red "snap: the module command is not /snap/bin/<name>.speechd:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"STORE=$home/snap/vibesupertonic/common"$'\n'* ]] \
        || { red "snap: the store was not asked of the daemon:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" SNAP="$rev" SNAP_NAME=vibesupertonic \
           bash "$rev/sandbox-setup.sh" bind 2>&1)" \
        || { red "snap, inside: exited non-zero: $out"; return 1; }
    [[ "$out" == *"Run this in a terminal"* && ! -e "$home/.local/share/applications" ]] \
        || { red "snap, inside: it did not refuse, or it wrote something:"; printf '%s\n' "$out"; return 1; }

    # ------------------------------------------------------------- flatpak
    local inst="$t/flatpak" commit active
    commit="$inst/app/$app_id/x86_64/stable/0a1b2c3d"
    active="$inst/app/$app_id/x86_64/stable/active"
    populate "$commit/files/lib/vibesupertonic"
    printf '[Application]\nname=%s\nruntime=org.freedesktop.Platform/x86_64/25.08\n' "$app_id" > "$commit/metadata"
    ln -s 0a1b2c3d "$active"
    mkdir -p "$inst/exports/bin"
    printf '#!/bin/sh\nexit 0\n' > "$inst/exports/bin/$app_id"; chmod 755 "$inst/exports/bin/$app_id"
    # A fake `flatpak` that answers the one question sandbox-setup.sh asks it.
    cat > "$bin/flatpak" <<FAKE
#!/bin/sh
case "\$*" in
    *"run --command=/app/lib/vibesupertonic/vibesupertonicd $app_id --print-store"*)
        echo "$home/.var/app/$app_id/data/vibesupertonic" ;;
    *) echo "fake flatpak: unexpected \$*" >&2; exit 1 ;;
esac
FAKE
    chmod 755 "$bin/flatpak"

    # Run from the COMMIT path, which is what `flatpak info --show-location`
    # prints and therefore what the documented command runs.
    local from="$commit/files/lib/vibesupertonic/sandbox-setup.sh"

    out="$("${env_base[@]}" bash "$from" bind 2>&1)" \
        || { red "flatpak: bind failed: $out"; return 1; }
    [[ "$out" == *"Exec=$active/files/lib/vibesupertonic/vst-ctl read"* ]] \
        || { red "flatpak: the hotkey does not run vst-ctl through the deployment's active link:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" != *"0a1b2c3d"* ]] \
        || { red "flatpak: a command names the commit directory, which the next update removes:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"Exec=$inst/exports/bin/$app_id"$'\n'* ]] \
        || { red "flatpak: the menu entry does not open the exported launcher:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"| NoDisplay=true"$'\n'* ]] \
        || { red "flatpak: the entry carrying the keys is visible beside the Flatpak's own:"; printf '%s\n' "$out"; return 1; }

    local wrapper="$home/.local/bin/vst-speechd"
    out="$("${env_base[@]}" bash "$from" speechd-install --check 2>&1)" \
        || { red "flatpak: speechd-install --check failed: $out"; return 1; }
    [[ ! -e "$wrapper" ]] \
        || { red "flatpak: --check wrote the module wrapper; a check must change nothing"; return 1; }

    for hflag in --help -h; do
        out="$("${env_base[@]}" bash "$from" speechd-install "$hflag" 2>&1)" \
            || { red "flatpak: speechd-install $hflag failed: $out"; return 1; }
        [[ ! -e "$wrapper" ]] \
            || { red "flatpak: $hflag wrote the module wrapper; help must change nothing"; return 1; }
    done

    out="$("${env_base[@]}" bash "$from" speechd-install --chekc 2>&1)" \
        && { red "flatpak: speechd-install --chekc unexpectedly succeeded: $out"; return 1; }
    [[ ! -e "$wrapper" ]] \
        || { red "flatpak: --chekc wrote the module wrapper; unknown flags must change nothing"; return 1; }

    mkdir -p "$(dirname "$wrapper")"
    printf 'SENTINEL\n' > "$wrapper"
    out="$("${env_base[@]}" bash "$from" speechd-install --force --chekc 2>&1)" \
        && { red "flatpak: speechd-install --force --chekc unexpectedly succeeded: $out"; return 1; }
    [[ "$(cat "$wrapper")" == "SENTINEL" ]] \
        || { red "flatpak: --force --chekc clobbered existing $wrapper"; return 1; }
    rm -f "$wrapper"

    out="$("${env_base[@]}" bash "$from" speechd-install 2>&1)" \
        || { red "flatpak: speechd-install failed: $out"; return 1; }
    [[ "$out" == *"MODULE=$wrapper"$'\n'* && -x "$wrapper" ]] \
        || { red "flatpak: the module command is not an executable ~/.local/bin/vst-speechd:"; printf '%s\n' "$out"; return 1; }
    local exec_line
    exec_line="$(awk '/^exec / && !seen { print; seen = 1 }' "$wrapper")"
    [[ "$exec_line" == "exec flatpak run --command=/app/lib/vibesupertonic/vst-speechd $app_id \"\$@\"" ]] \
        || { red "flatpak: the wrapper runs the wrong thing: $exec_line"; return 1; }
    [[ "$out" == *"STORE=$home/.var/app/$app_id/data/vibesupertonic"$'\n'* ]] \
        || { red "flatpak: the store was not asked of the daemon:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_base[@]}" bash "$from" speechd-install --remove 2>&1)" \
        || { red "flatpak: speechd-install --remove failed: $out"; return 1; }
    [[ ! -e "$wrapper" ]] \
        || { red "flatpak: --remove left the wrapper behind in PATH"; return 1; }

    # The Flatpak's inside-refusal needs a real /.flatpak-info, so it is checked
    # against an installed deployment by pack-flatpak.sh --test-install instead.

    # --------------------------------------------------------------- neither
    out="$("${env_base[@]}" bash "$script" bind 2>&1)" \
        && { red "outside any package it did not refuse: $out"; return 1; }
    [[ "$out" == *"not running from an installed snap or Flatpak"* ]] \
        || { red "outside any package it refused with the wrong sentence: $out"; return 1; }

    # ---------------------------------------- keybindings: preserve / reset / set
    mkdir -p "$home/.config"
    cat > "$home/.config/kglobalshortcutsrc" <<'KRC'
[services][vibesupertonic.desktop]
Read=Ctrl+Alt+S
Stop=none
KRC

    # Re-bind WITHOUT --reset-bindings: Read and Stop must be preserved (never
    # rewritten by kwriteconfig6), while newly added actions (e.g. Faster) get
    # bound to defaults.
    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" bash "$rev/sandbox-setup.sh" bind 2>&1)" \
        || { red "kde preserve: bind failed: $out"; return 1; }
    [[ "$out" == *"keeping existing binding for VibeSuperTonic: Speak selection: Ctrl+Alt+S"* ]] \
        || { red "kde preserve: custom Read binding was not preserved:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"keeping VibeSuperTonic: Stop speaking unassigned"* ]] \
        || { red "kde preserve: cleared Stop binding was not kept unassigned:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" != *"--key Read "* && "$out" != *"--key Stop "* ]] \
        || { red "kde preserve: kwriteconfig6 overwrote Read or Stop:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"--key Faster "* ]] \
        || { red "kde preserve: missing action Faster was not bound to its default:"; printf '%s\n' "$out"; return 1; }

    # --reset-bindings MUST overwrite Read and Stop back to defaults.
    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" bash "$rev/sandbox-setup.sh" bind --reset-bindings 2>&1)" \
        || { red "kde reset: bind --reset-bindings failed: $out"; return 1; }
    [[ "$out" == *"--key Read "* && "$out" == *"--key Stop "* ]] \
        || { red "kde reset: --reset-bindings did not rewrite Read and Stop:"; printf '%s\n' "$out"; return 1; }

    # --set Action=Accel MUST write the requested key (and clear 'none') while
    # preserving untouched existing entries.
    out="$("${env_base[@]}" VST_SANDBOX_SNAP_ROOT="$snap" bash "$rev/sandbox-setup.sh" bind --set Read=Ctrl+Alt+R --set=Faster=none 2>&1)" \
        || { red "kde --set: bind --set failed: $out"; return 1; }
    [[ "$out" == *"--key Read Ctrl+Alt+R"* ]] \
        || { red "kde --set: Read was not set to Ctrl+Alt+R:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"--key Faster ''"* ]] \
        || { red "kde --set: Faster=none was not cleared:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" != *"--key Stop "* ]] \
        || { red "kde --set: untouched Stop was overwritten:"; printf '%s\n' "$out"; return 1; }

    # Unknown action in --set must fail cleanly.
    out="$("${env_base[@]}" bash "$rev/keybindings.sh" bind "$rev" --set BogusAction=Ctrl+R 2>&1)" \
        && { red "kde --set: unknown action was accepted: $out"; return 1; }

    # Cinnamon / gsettings backend: custom0 already holds user-chosen <Control><Alt>s
    # for Read; re-bind must update `command` without touching `binding` on custom0,
    # --reset-bindings must rewrite `binding` on custom0, and --set Read=Ctrl+Alt+R
    # must convert and write `<Control><Alt>r`.
    cat > "$bin/gsettings" <<'FAKEGS'
#!/usr/bin/env bash
case "$1" in
    list-schemas)
        printf 'org.cinnamon.desktop.keybindings\norg.cinnamon.desktop.keybindings.custom-keybinding\n'
        ;;
    range)
        printf 'type as\n'
        ;;
    get)
        if [[ "$2" == "org.cinnamon.desktop.keybindings" && "$3" == "custom-list" ]]; then
            printf "['custom0']\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "name" ]]; then
            printf "'VibeSuperTonic: Speak selection'\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "command" ]]; then
            printf "'/old/path/vst-ctl read'\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "binding" ]]; then
            printf "['<Control><Alt>s']\n"
        else
            printf "''\n"
        fi
        ;;
    list-recursively)
        ;;
    *)
        ;;
esac
exit 0
FAKEGS
    chmod 755 "$bin/gsettings"

    local env_cin=(env -i PATH="$bin:/usr/bin:/bin" HOME="$home"
                   XDG_CONFIG_HOME="$home/.config" XDG_DATA_HOME="$home/.local/share"
                   VST_KB_DRY_RUN=1 VST_KB_BACKEND=cinnamon)

    out="$("${env_cin[@]}" bash "$rev/keybindings.sh" bind "$rev" 2>&1)" \
        || { red "cinnamon preserve: bind failed: $out"; return 1; }
    [[ "$out" == *"custom0/ command "* && "$out" != *"custom0/ binding "* ]] \
        || { red "cinnamon preserve: custom0 command was not updated or binding was clobbered:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"custom1/ binding "* ]] \
        || { red "cinnamon preserve: missing custom1 was not bound:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_cin[@]}" bash "$rev/keybindings.sh" bind "$rev" --reset-bindings 2>&1)" \
        || { red "cinnamon reset: bind --reset-bindings failed: $out"; return 1; }
    [[ "$out" == *"custom0/ binding "* ]] \
        || { red "cinnamon reset: --reset-bindings did not rewrite custom0 binding:"; printf '%s\n' "$out"; return 1; }

    out="$("${env_cin[@]}" bash "$rev/keybindings.sh" bind "$rev" --set Read=Ctrl+Alt+R 2>&1)" \
        || { red "cinnamon --set: bind --set failed: $out"; return 1; }
    [[ "$out" == *"custom0/ binding "* && "$out" == *'\<Control\>\<Alt\>r'* ]] \
        || { red "cinnamon --set: Read=Ctrl+Alt+R did not write <Control><Alt>r on custom0:"; printf '%s\n' "$out"; return 1; }

    # Issue #8 regression: sandbox-setup.sh runs with `set -euo pipefail` and
    # sources keybindings.sh. Real Cinnamon desktops have non-VibeSuperTonic
    # custom shortcuts plus list-recursively lines containing `@as []` and
    # modifier-less keys like `'Print'`. Bind must finish all 8 shortcuts and
    # write custom-list rather than exiting silently after the first one.
    cat > "$bin/gsettings" <<'FAKEGS_CIN_REAL'
#!/usr/bin/env bash
case "$1" in
    list-schemas)
        printf 'org.cinnamon.desktop.keybindings\norg.cinnamon.desktop.keybindings.custom-keybinding\norg.cinnamon.desktop.keybindings.media-keys\n'
        ;;
    range)
        printf 'type as\n'
        ;;
    get)
        if [[ "$2" == "org.cinnamon.desktop.keybindings" && "$3" == "custom-list" ]]; then
            printf "['custom0', 'custom1', 'custom2']\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "name" ]]; then
            printf "'User shortcut 0'\n"
        elif [[ "$2" == *"/custom1/" && "$3" == "name" ]]; then
            printf "'User shortcut 1'\n"
        elif [[ "$2" == *"/custom2/" && "$3" == "name" ]]; then
            printf "'User shortcut 2'\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "command" ]]; then
            printf "'x-terminal-emulator'\n"
        elif [[ "$2" == *"/custom1/" && "$3" == "command" ]]; then
            printf "'nemo'\n"
        elif [[ "$2" == *"/custom2/" && "$3" == "command" ]]; then
            printf "'gedit'\n"
        elif [[ "$2" == *"/custom0/" && "$3" == "binding" ]]; then
            printf "['<Control><Alt>t']\n"
        elif [[ "$2" == *"/custom1/" && "$3" == "binding" ]]; then
            printf "['<Super>e']\n"
        elif [[ "$2" == *"/custom2/" && "$3" == "binding" ]]; then
            printf "['<Super>g']\n"
        else
            printf "''\n"
        fi
        ;;
    list-recursively)
        if [[ "$2" == "org.cinnamon.desktop.keybindings" ]]; then
            printf "org.cinnamon.desktop.keybindings custom-list ['custom0', 'custom1', 'custom2']\n"
        elif [[ "$2" == "org.cinnamon.desktop.keybindings.media-keys" ]]; then
            printf "org.cinnamon.desktop.keybindings.media-keys screensaver @as []\n"
            printf "org.cinnamon.desktop.keybindings.media-keys screenshot ['Print']\n"
        fi
        ;;
    *)
        ;;
esac
exit 0
FAKEGS_CIN_REAL
    chmod 755 "$bin/gsettings"

    out="$("${env_cin[@]}" bash "$from" bind 2>&1)" \
        || { red "cinnamon flatpak bind failed under set -euo pipefail: $out"; return 1; }
    [[ "$out" == *"adding shortcut custom3"* && "$out" == *"adding shortcut custom10"* ]] \
        || { red "cinnamon flatpak bind stopped before adding all 8 shortcuts:"; printf '%s\n' "$out"; return 1; }
    [[ "$out" == *"gsettings set org.cinnamon.desktop.keybindings custom-list "* && "$out" == *"custom10"* ]] \
        || { red "cinnamon flatpak bind did not write custom-list:"; printf '%s\n' "$out"; return 1; }

    # Conflict scan on Cinnamon must still detect real conflicts with existing
    # user custom shortcuts and warn rather than stealing them.
    out="$("${env_cin[@]}" bash "$from" bind --set Read=Super+E 2>&1)" \
        || { red "cinnamon flatpak bind --set conflict check failed: $out"; return 1; }
    [[ "$out" == *'custom shortcut "User shortcut 1"'* ]] \
        || { red "cinnamon flatpak bind did not report conflict with User shortcut 1:"; printf '%s\n' "$out"; return 1; }

    return 0
}

if [[ "${1:-}" == --negative-control ]]; then
    sab="$(mktemp -d)"
    # shellcheck disable=SC2064
    trap "rm -rf '$sab'" EXIT
    # sed programs matching the script's own text, so single quotes are meant.
    # shellcheck disable=SC2016
    declare -A breaks=(
        [flatpak-commit-path]='s|stable_deploy="$(dirname "$deploy")/active"|stable_deploy="$deploy"|'
        [snap-ctl-in-mount]='s|\[\[ "$kind" == snap \]\] \&\& VST_KB_CTL_COMMAND="$ctl_cmd"|:|'
        [wrapper-on-check]='s/--no-restart|--force)/--no-restart|--force|--check)/'
        [wrapper-on-help]='s/--no-restart|--force)/--no-restart|--force|-h|--help)/'
        [wrapper-on-typo]='s/\*) *installing=0 ;;/\*) ;;/'
        [menu-entry-visible]='s|export VST_KB_KDE_NO_DISPLAY=1|:|'
    )
    for name in "${!breaks[@]}"; do
        sed "${breaks[$name]}" "$root/build/sandbox-setup.sh" > "$sab/sandbox-setup.sh"
        if cmp -s "$sab/sandbox-setup.sh" "$root/build/sandbox-setup.sh"; then
            red "negative control '$name' changed nothing; the sabotage no longer matches the script"
            exit 1
        fi
        if run_checks "$sab/sandbox-setup.sh" "$root/build/keybindings.sh" >/dev/null 2>&1; then
            red "negative control '$name' was NOT caught"
            exit 1
        fi
        green "negative control '$name' caught"
    done

    # shellcheck disable=SC2016
    declare -A kb_breaks=(
        [kb-clobber-custom-kde]='s/if (( ! reset_bindings )) && existing="\$(_vst_kde_existing_binding/if false \&\& existing="\$(_vst_kde_existing_binding/'
        [kb-clobber-custom-cinnamon]='s/if \[\[ -n "\$existing_id" \]\] && (( ! reset_bindings )); then/if false; then/'
        [kb-ignore-reset-bindings]='s/reset_bindings=1/reset_bindings=0/'
        [kb-ignore-set-flag]='s/_VST_KB_SET_PRESENT\[\$act_idx\]=1/_VST_KB_SET_PRESENT[\$act_idx]=0/'
        [kb-cinnamon-conflicts-exit-1]='/^_vst_kb_conflicts()/,/^}/ { s/    return 0/    [[ "$want" == "__never__" ]] \&\& true/; }'
        [kb-cinnamon-miss-conflict]='s/printf '\''custom shortcut "%s"\\n'\'' "\$(_vst_kb_get "\$id" name)"/true/'
    )
    for name in "${!kb_breaks[@]}"; do
        sed "${kb_breaks[$name]}" "$root/build/keybindings.sh" > "$sab/keybindings.sh"
        if cmp -s "$sab/keybindings.sh" "$root/build/keybindings.sh"; then
            red "negative control '$name' changed nothing; the sabotage no longer matches keybindings.sh"
            exit 1
        fi
        if run_checks "$root/build/sandbox-setup.sh" "$sab/keybindings.sh" >/dev/null 2>&1; then
            red "negative control '$name' was NOT caught"
            exit 1
        fi
        green "negative control '$name' caught"
    done
fi

if run_checks "$root/build/sandbox-setup.sh" "$root/build/keybindings.sh"; then
    green "sandbox-setup.sh & keybindings.sh: snap/Flatpak commands, custom-key preservation, --reset-bindings, --set, module, store and refusals all correct"
else
    exit 1
fi
