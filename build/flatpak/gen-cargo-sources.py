#!/usr/bin/env python3
"""Generate Flathub offline Cargo sources from build/polyg2p-ffi/Cargo.lock.

    python3 build/flatpak/gen-cargo-sources.py [-o build/flatpak/cargo-sources.json]

Reads the committed Cargo.lock (stdlib tomllib only, zero external dependencies)
and emits a flatpak-builder sources JSON array containing every crates.io crate
archive (pinned by SHA-256) plus its inline .cargo-checksum.json under
`build/polyg2p-ffi/cargo-vendor/<name>-<version>`.

The pinned `polyg2p` git repository itself is declared directly in
`io.github.hananel_hazan.VibeSuperTonic.source.yml.in` so `pack-flatpak.sh`
cross-checks its commit SHA against `build/build-polyg2p.sh`'s `PIN=`.
"""
from __future__ import annotations

import argparse
import json
import pathlib
import re
import sys
import tomllib

VENDOR_DEST_ROOT = "build/polyg2p-ffi/cargo-vendor"
CRATES_IO_SOURCE = "registry+https://github.com/rust-lang/crates.io-index"


def generate(lock_path: pathlib.Path) -> list[dict]:
    data = tomllib.loads(lock_path.read_text(encoding="utf-8"))
    packages = data.get("package", [])
    crates = [
        p for p in packages
        if p.get("source") == CRATES_IO_SOURCE
    ]
    if not crates:
        raise SystemExit(f"no crates.io packages found in {lock_path}")

    crates.sort(key=lambda p: (p["name"], p["version"]))
    sources: list[dict] = []
    for pkg in crates:
        name = pkg["name"]
        version = pkg["version"]
        checksum = pkg.get("checksum", "")
        if not re.fullmatch(r"[0-9a-f]{64}", checksum):
            raise SystemExit(f"crate {name} {version} has invalid checksum: {checksum!r}")

        dest = f"{VENDOR_DEST_ROOT}/{name}-{version}"
        sources.append({
            "type": "archive",
            "archive-type": "tar-gzip",
            "url": f"https://static.crates.io/crates/{name}/{name}-{version}.crate",
            "sha256": checksum,
            "dest": dest,
        })
        sources.append({
            "type": "inline",
            "contents": json.dumps({"package": checksum, "files": {}}, separators=(",", ":")),
            "dest": dest,
            "dest-filename": ".cargo-checksum.json",
        })
    return sources


def main() -> int:
    root = pathlib.Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--lock",
        type=pathlib.Path,
        default=root / "build" / "polyg2p-ffi" / "Cargo.lock",
        help="Path to Cargo.lock",
    )
    parser.add_argument(
        "-o", "--output",
        type=pathlib.Path,
        default=root / "build" / "flatpak" / "cargo-sources.json",
        help="Output JSON path",
    )
    args = parser.parse_args()

    sources = generate(args.lock)
    text = json.dumps(sources, indent=2) + "\n"
    args.output.write_text(text, encoding="utf-8")
    print(f"wrote {len(sources) // 2} crates ({len(sources)} Flatpak source entries) -> {args.output}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
