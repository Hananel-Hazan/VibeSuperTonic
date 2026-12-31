#!/usr/bin/env bash
# Shared helper functions for VibeSuperTonic's optional GPU pack installers
# (install-gpu.sh, install-openvino.sh, install-webgpu.sh). Sourced, not run.

_vst_validate_install_dir() {
  local dir="$1"
  local hint="${2:-}"
  if [ ! -f "$dir/vibesupertonicd" ] && [ ! -d "$dir/models" ] && [ ! -d "$dir/data" ]; then
    echo "$dir has no vibesupertonicd, models/ or data/ in it, so it is not" >&2
    if [ -n "$hint" ]; then
      echo "an install or a store. Pass --dir <directory>, or run the AppImage as:" >&2
      echo "    $hint" >&2
    else
      echo "an install or a store. Pass --dir <directory>." >&2
    fi
    exit 2
  fi
}

_vst_stop_daemon() {
  # By /proc/<pid>/exe where that identifies it — a tarball daemon — and
  # otherwise by asking the client, because an AppImage daemon's exe is a path
  # inside a mount that this script has no way to predict. Never pkill -f.
  local dir="${1:-${install_dir:-}}"
  local pid ctl
  for pid in $(pgrep -x vibesupertonicd 2>/dev/null || true); do
    if [ "$(readlink -f "/proc/$pid/exe" 2>/dev/null || true)" = "$dir/vibesupertonicd" ]; then
      echo "stopping the running daemon (pid $pid) first"
      "$dir/vst-ctl" shutdown --no-start >/dev/null 2>&1 || kill "$pid" 2>/dev/null || true
      sleep 1
      return 0
    fi
  done

  for ctl in "$dir/vst-ctl" "$HOME/.local/bin/vst-ctl"; do
    if [ -x "$ctl" ]; then
      if "$ctl" shutdown --no-start >/dev/null 2>&1; then
        echo "stopped the running daemon first"
        sleep 1
      fi
      return 0
    fi
  done
}

_vst_confirm_prompt() {
  local yes="${1:-0}" answer=""
  if [ "$yes" != 1 ]; then
    read -r -p "Continue? [y/N] " answer || answer=""   # EOF (no tty): a no, said out loud
    case "$answer" in [yY]*) ;; *) echo "nothing was downloaded."; exit 0 ;; esac
  fi
}

_vst_download_file() {
  local url="$1" dest="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fL --progress-bar -o "$dest" "$url"
  elif command -v wget >/dev/null 2>&1; then
    wget -q --show-progress -O "$dest" "$url"
  else
    echo "curl or wget is required to fetch $url." >&2
    exit 1
  fi
}

_vst_verify_sha() {
  local algo="$1" file="$2" expected="$3" label="$4"
  local actual=""
  case "$algo" in
    256)
      if command -v sha256sum >/dev/null 2>&1; then
        actual=$(sha256sum "$file" | cut -d' ' -f1)
      elif command -v python3 >/dev/null 2>&1; then
        actual=$(python3 -c 'import hashlib,sys;print(hashlib.sha256(open(sys.argv[1],"rb").read()).hexdigest())' "$file")
      else
        echo "neither sha256sum nor python3 is available to verify the download." >&2
        exit 1
      fi
      ;;
    512)
      if command -v sha512sum >/dev/null 2>&1; then
        actual=$(sha512sum "$file" | cut -d' ' -f1)
      elif command -v python3 >/dev/null 2>&1; then
        actual=$(python3 -c 'import hashlib,sys;print(hashlib.sha512(open(sys.argv[1],"rb").read()).hexdigest())' "$file")
      else
        echo "neither sha512sum nor python3 is available to verify the download." >&2
        exit 1
      fi
      ;;
    *)
      echo "unsupported checksum algorithm: $algo" >&2
      exit 1
      ;;
  esac

  if [ "$actual" != "$expected" ]; then
    rm -f "$file"
    echo >&2
    echo "The $label package does not match its pinned hash." >&2
    echo "  expected  $expected" >&2
    echo "  got       $actual" >&2
    echo >&2
    echo "Nothing has been installed and the download has been deleted. This library" >&2
    echo "is loaded into the speech daemon, so it is not something to install anyway." >&2
    echo "A corrupted or truncated download is the likely cause - try again. If it" >&2
    echo "happens twice, do not work around it." >&2
    exit 1
  fi
  echo "    verified against the pinned SHA-$algo"
}
