#!/usr/bin/env bash
#
# Build the stripped Rust C-ABI libpolyg2p.so that BlueTTS V3 phonemises with,
# and compose the polyg2p/ payload the release archive ships.
#
#     bash build/build-polyg2p.sh [-o DIR] [--clean] [--offline]
#                                 [--polyg2p-src DIR] [--vendor-dir DIR]
#
# Apache-2.0, zero eSpeak / GPL code or data. Run before build/pack-tar.sh; the
# packer refuses to compose an archive whose polyg2p payload is missing or built
# from a different revision.

set -euo pipefail

# Exact maxmelichov/polyg2p commit pinned by notmax123/BlueV3-onnx MANIFEST.json
# (v0.1.0). pack-tar.sh and pack-flatpak.sh compare this line against BUILD-INFO,
# Cargo.toml, and the Flathub source manifest so a stale build cannot ship.
PIN=cbb613499adcda2d3039861c7d347c902e60fbd0
REPO_URL="https://github.com/maxmelichov/polyg2p.git"
MAX_BYTES=$((4 * 1024 * 1024))

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ffi_dir="$root/build/polyg2p-ffi"
out="$root/build/polyg2p-out"
clean=0
offline=0
polyg2p_src=""
vendor_dir=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        -o|--out)      out="${2:?}"; shift 2 ;;
        --clean)       clean=1; shift ;;
        --offline)     offline=1; shift ;;
        --polyg2p-src) polyg2p_src="${2:?}"; shift 2 ;;
        --vendor-dir)  vendor_dir="${2:?}"; shift 2 ;;
        -h|--help)
            sed -n '3,9p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 64 ;;
    esac
done

step() { printf '\n\033[36m>>> %s\033[0m\n' "$*"; }
info() { printf '    %s\n' "$*"; }
die()  { printf '\033[31merror: %s\033[0m\n' "$*" >&2; exit 1; }

# Support portable AppImage $HOME environments where rustup lives under the real user home.
if ! command -v cargo >/dev/null 2>&1 || ! rustc --version >/dev/null 2>&1; then
    real_home="$(getent passwd "$(id -u)" | cut -d: -f6 || true)"
    if [[ -n "$real_home" && -d "$real_home/.rustup" ]]; then
        export RUSTUP_HOME="${RUSTUP_HOME:-$real_home/.rustup}"
        export CARGO_HOME="${CARGO_HOME:-$real_home/.cargo}"
        [[ -d "$real_home/.cargo/bin" ]] && export PATH="$real_home/.cargo/bin:$PATH"
    fi
fi

for tool in cargo rustc git nm objdump strip python3; do
    command -v "$tool" >/dev/null 2>&1 || die "$tool is required"
done
rustc --version >/dev/null 2>&1 || die "rustc is not configured (set RUSTUP_HOME/CARGO_HOME or install a rustup toolchain)"

# Ensure Cargo.toml and Cargo.lock agree with PIN before building.
toml_rev="$(awk -F'"' '/maxmelichov\/polyg2p\.git/ { for (i = 1; i <= NF; i++) if ($i ~ /^[0-9a-f]{40}$/) { print $i; exit } }' "$ffi_dir/Cargo.toml")"
[[ "$toml_rev" == "$PIN" ]] \
    || die "build/polyg2p-ffi/Cargo.toml pins '${toml_rev:-nothing}' but build-polyg2p.sh pins $PIN"
[[ -f "$ffi_dir/Cargo.lock" ]] \
    || die "build/polyg2p-ffi/Cargo.lock is missing — commit the lockfile for reproducible builds"
lock_has_pin="$(grep -c "rev=$PIN#$PIN" "$ffi_dir/Cargo.lock" || true)"
(( lock_has_pin > 0 )) \
    || die "build/polyg2p-ffi/Cargo.lock does not pin polyg2p rev $PIN"

mkdir -p "$out"
out="$(cd "$out" && pwd)"
src="$out/src"
target_dir="$out/target"
payload="$out/polyg2p"

(( clean )) && rm -rf "$target_dir" "$payload"

# ------------------------------------------------------------------ source
# We always need the upstream tree at $PIN for LICENSE and NOTICE (and in
# --offline Flathub builds, to vendor polyg2p itself with zero network access).
if [[ -n "$polyg2p_src" ]]; then
    [[ -d "$polyg2p_src" ]] || die "--polyg2p-src $polyg2p_src does not exist"
    src="$(cd "$polyg2p_src" && pwd)"
else
    if [[ ! -d "$src/.git" ]]; then
        (( offline )) && die "--offline requires --polyg2p-src <dir> when $src is not already cloned"
        step "Cloning maxmelichov/polyg2p"
        git clone --filter=blob:none "$REPO_URL" "$src"
    fi
    git -C "$src" checkout -q "$PIN" 2>/dev/null || {
        (( offline )) && die "commit $PIN is not in $src and --offline is set"
        git -C "$src" fetch -q origin "$PIN"
        git -C "$src" checkout -q "$PIN"
    }
fi

full_sha="$(git -C "$src" rev-parse HEAD 2>/dev/null || true)"
[[ "$full_sha" == "$PIN" ]] \
    || die "polyg2p source at $src is at '${full_sha:-not a git checkout}', expected $PIN"
[[ -z "$(git -C "$src" status --porcelain --untracked-files=no)" ]] \
    || die "polyg2p checkout at $src has local modifications; build only from unmodified $PIN"
[[ -f "$src/LICENSE" && -f "$src/NOTICE" ]] \
    || die "polyg2p checkout at $src is missing LICENSE or NOTICE"
info "polyg2p source verified at $full_sha"

# ------------------------------------------------------------------ build
step "Building libpolyg2p.so ($(rustc --version))"

cargo_args=(
    build
    --manifest-path "$ffi_dir/Cargo.toml"
    --release
    --locked
    --target-dir "$target_dir"
)

vendor_stage=""
cleanup() {
    if [[ -n "$vendor_stage" && -d "$vendor_stage" ]]; then
        rm -rf "$vendor_stage"
    fi
}
trap cleanup EXIT

if (( offline )) || [[ -n "$vendor_dir" ]]; then
    [[ -n "$vendor_dir" && -d "$vendor_dir" ]] \
        || die "--offline requires --vendor-dir <dir> with vendored crates.io dependencies"
    vendor_dir="$(cd "$vendor_dir" && pwd)"
    vendor_stage="$(mktemp -d)"
    # Link every vendored crates.io crate and add polyg2p from $src with a
    # minimal .cargo-checksum.json so `cargo build --offline --locked` resolves
    # both crates.io and the pinned git dependency without touching the network.
    for entry in "$vendor_dir"/*; do
        [[ -e "$entry" ]] || continue
        ln -s "$entry" "$vendor_stage/$(basename "$entry")"
    done
    mkdir -p "$vendor_stage/polyg2p"
    ( cd "$src" && tar --exclude='.git' --exclude='target' -cf - . ) \
        | ( cd "$vendor_stage/polyg2p" && tar -xf - )
    printf '{"files":{}}\n' > "$vendor_stage/polyg2p/.cargo-checksum.json"

    git_source_key="git+${REPO_URL}?rev=${PIN}"
    cargo_args+=(
        --offline
        --config "source.crates-io.replace-with=\"vendored-sources\""
        --config "source.\"${git_source_key}\".git=\"${REPO_URL}\""
        --config "source.\"${git_source_key}\".rev=\"${PIN}\""
        --config "source.\"${git_source_key}\".replace-with=\"vendored-sources\""
        --config "source.vendored-sources.directory=\"${vendor_stage}\""
    )
    info "offline mode using vendored crates in $vendor_dir + polyg2p $PIN"
fi

cargo "${cargo_args[@]}"

built_lib="$target_dir/release/libpolyg2p.so"
[[ -f "$built_lib" ]] || die "cargo build did not produce $built_lib"

# ------------------------------------------------------- verify binary
step "Checking libpolyg2p.so"

for sym in polyg2p_create polyg2p_phonemize polyg2p_free_string polyg2p_destroy; do
    (( $(nm -D "$built_lib" | grep -c " T ${sym}$") > 0 )) \
        || die "required C-ABI symbol '$sym' is not exported by $built_lib"
done
info "all 4 C-ABI exports present (create, phonemize, free_string, destroy)"

# Only standard system libraries allowed — never libespeak, libsonic, etc.
while IFS= read -r libname; do
    [[ -z "$libname" ]] && continue
    case "$libname" in
        libc.so.6|libm.so.6|libgcc_s.so.1|ld-linux-x86-64.so.2|libdl.so.2|libpthread.so.0) ;;
        *) die "libpolyg2p.so links unexpected library: $libname" ;;
    esac
done < <(objdump -p "$built_lib" | awk '/NEEDED/ {print $2}')
info "dynamic dependencies clean (system libc/libm/libgcc_s only)"

floor="$(objdump -T "$built_lib" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1)"
[[ -n "$floor" ]] || die "could not determine GLIBC symbol floor of $built_lib"
[[ "$(printf '2.34\n%s\n' "$floor" | sort -V | tail -1)" == "2.34" ]] \
    || die "libpolyg2p.so glibc floor is $floor, above the 2.34 limit"
info "glibc floor $floor (<= 2.34)"

# ----------------------------------------------------------------- payload
step "Composing the polyg2p/ payload"
rm -rf "$payload"
mkdir -p "$payload"

install -m 644 "$built_lib" "$payload/libpolyg2p.so"
strip --strip-unneeded "$payload/libpolyg2p.so"

lib_bytes=$(stat -c%s "$payload/libpolyg2p.so")
(( lib_bytes <= MAX_BYTES )) \
    || die "libpolyg2p.so is $(numfmt --to=iec "$lib_bytes"), over the 4 MiB budget"
info "libpolyg2p.so size $(numfmt --to=iec "$lib_bytes") ($lib_bytes bytes, <= 4 MiB)"

# Behavioural probe via ctypes: proves the shipped .so loads cleanly and
# executes all 4 C-ABI functions with no crash or empty output.
python3 - "$payload/libpolyg2p.so" <<'PY'
import ctypes, sys
lib = ctypes.CDLL(sys.argv[1])
lib.polyg2p_create.argtypes = [ctypes.c_char_p]
lib.polyg2p_create.restype = ctypes.c_void_p
lib.polyg2p_phonemize.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p]
lib.polyg2p_phonemize.restype = ctypes.c_void_p
lib.polyg2p_free_string.argtypes = [ctypes.c_void_p]
lib.polyg2p_free_string.restype = None
lib.polyg2p_destroy.argtypes = [ctypes.c_void_p]
lib.polyg2p_destroy.restype = None

h = lib.polyg2p_create(None)
assert h, "polyg2p_create(NULL) returned NULL"
try:
    for lang, text in [
        ("en", "Hello world."),
        ("es", "Hola mundo."),
        ("es-419", "Zapato y lluvia."),
        ("de", "Guten Tag."),
        ("it", "Ciao mondo."),
        ("ru", "Привет мир."),
    ]:
        p = lib.polyg2p_phonemize(h, text.encode("utf-8"), lang.encode("utf-8"))
        assert p, f"polyg2p_phonemize returned NULL for lang={lang}"
        s = ctypes.string_at(p).decode("utf-8")
        lib.polyg2p_free_string(p)
        assert s.strip(), f"empty IPA for lang={lang}"
    # Unknown language and null pointers must return NULL safely.
    assert lib.polyg2p_phonemize(h, b"test", b"xx") is None
    assert lib.polyg2p_phonemize(None, b"test", b"en") is None
    lib.polyg2p_free_string(None)
finally:
    lib.polyg2p_destroy(h)
    lib.polyg2p_destroy(None)
PY
info "behavioural C-ABI probe passed (en, es, es-419, de, it, ru + null/unknown guards)"

# Compose LICENSE-POLYG2P.txt from upstream NOTICE + LICENSE.
cat > "$payload/LICENSE-POLYG2P.txt" <<EOF
polyg2p — Apache License 2.0
============================

This archive INCLUDES libpolyg2p.so, in polyg2p/. It is a stripped Rust C-ABI
wrapper (build/polyg2p-ffi/) around maxmelichov/polyg2p, used by the optional
BlueTTS V3 engine for English, Spanish, German, Italian, and Russian G2P.
It contains NO eSpeak NG or GPL code or data, and NO CC-BY-SA lexicons
(de.lex and it.lex are excluded; optional Apache-2.0/BSD/MIT data files under
polyg2p_data_nolex/ are downloaded on demand with BlueTTS weights).

  commit    $full_sha
  source    https://github.com/maxmelichov/polyg2p/tree/$full_sha
  wrapper   build/polyg2p-ffi/ in VibeSuperTonic
  terms     Apache License, Version 2.0 (see full text below)

-------------------------------------------------------------------------------
UPSTREAM NOTICE (maxmelichov/polyg2p @ $full_sha)
-------------------------------------------------------------------------------
$(cat "$src/NOTICE")

-------------------------------------------------------------------------------
UPSTREAM LICENSE (Apache License, Version 2.0)
-------------------------------------------------------------------------------
$(cat "$src/LICENSE")
EOF

cat > "$payload/BUILD-INFO" <<EOF
polyg2p, built for VibeSuperTonic by build/build-polyg2p.sh
commit      $full_sha
pin         $PIN
library     libpolyg2p.so
glibc       $floor
bytes       $lib_bytes
rustc       $(rustc --version)
profile     opt-level=z lto=true codegen-units=1 panic=unwind strip=true
source      https://github.com/maxmelichov/polyg2p/tree/$full_sha
licence     Apache-2.0 — see LICENSE-POLYG2P.txt beside this file
EOF

payload_bytes=$(du -sb "$payload" | cut -f1)
(( payload_bytes <= MAX_BYTES )) \
    || die "polyg2p/ payload is $(numfmt --to=iec "$payload_bytes"), over the 4 MiB budget"

step "Done"
info "payload   $(numfmt --to=iec "$payload_bytes")  ${payload#"$root/"}"
info "library   $(numfmt --to=iec "$lib_bytes")  polyg2p/libpolyg2p.so"
info "glibc     $floor"
