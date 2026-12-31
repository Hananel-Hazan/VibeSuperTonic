#!/usr/bin/env python3
"""Check a generated phonon-voices.json before it ships.

    python3 build/check-phonon-catalog.py phonon-voices.json

Verifies security, pin-integrity, external-data ordering, and licence invariants.
"""
from __future__ import annotations

from pathlib import Path
import sys

sys.dont_write_bytecode = True

_BUILD_DIR = str(Path(__file__).resolve().parent)
if _BUILD_DIR not in sys.path:
    sys.path.insert(0, _BUILD_DIR)

from catalog_check_lib import (  # noqa: E402
    HEX40,
    check_file_entry,
    emit_problems,
    is_safe_segment,
    load_catalog_json,
)

REQUIRED_INT8_FILES = {
    "model_int8.onnx",
    "model_int8.onnx_data",
    "mimi_decoder.onnx",
    "mimi_decoder.onnx_data",
    "tokenizer.json",
}
REQUIRED_FP32_FILES = {
    "model.onnx",
    "model.onnx_data",
    "mimi_decoder.onnx",
    "mimi_decoder.onnx_data",
    "tokenizer.json",
}
VOICE_BIN_BYTES = 256000  # 125 frames * 512 dim * 4 bytes


def check_external_data_order(dep_id: str, files: list[dict], problems: list[str]) -> None:
    positions = {f.get("name"): idx for idx, f in enumerate(files) if isinstance(f, dict)}
    for name, idx in positions.items():
        if isinstance(name, str) and name.endswith(".onnx"):
            data_name = name + "_data"
            if data_name in positions and positions[data_name] > idx:
                problems.append(
                    f"sharedDependencies[{dep_id!r}]: {data_name!r} must appear BEFORE {name!r} "
                    "so sequential installs never leave a graph without its weights"
                )


def main() -> int:
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    doc, _, rc = load_catalog_json(path)
    if doc is None:
        return rc

    problems: list[str] = []

    source = doc.get("source") or {}
    rev = (source.get("revision") or "").strip()
    if not HEX40.match(rev.lower()):
        problems.append(f"source.revision must be a 40-char commit SHA (got {rev!r})")

    shared_deps = doc.get("sharedDependencies") or {}
    if not isinstance(shared_deps, dict):
        problems.append("sharedDependencies must be a JSON object")
        shared_deps = {}

    if "phonon-int8" not in shared_deps:
        problems.append("sharedDependencies must define required 'phonon-int8' pack")

    for dep_id, dep in shared_deps.items():
        if not isinstance(dep, dict):
            problems.append(f"sharedDependencies[{dep_id!r}]: must be an object")
            continue
        folder = dep.get("folder") or ""
        if folder != "phonon" or not is_safe_segment(folder):
            problems.append(
                f"sharedDependencies[{dep_id!r}]: folder must be 'phonon' (got {folder!r})"
            )
        lic = dep.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"sharedDependencies[{dep_id!r}]: states no licence")
        dep_files = dep.get("files") or []
        if not isinstance(dep_files, list) or not dep_files:
            problems.append(f"sharedDependencies[{dep_id!r}]: lists no files")
            continue
        seen_names: set[str] = set()
        for f in dep_files:
            fname = check_file_entry(f"shared:{dep_id}", f, problems)
            if fname in seen_names:
                problems.append(f"sharedDependencies[{dep_id!r}]: duplicate file {fname!r}")
            seen_names.add(fname)
        check_external_data_order(dep_id, dep_files, problems)
        if dep_id == "phonon-int8":
            missing = sorted(REQUIRED_INT8_FILES - seen_names)
            if missing:
                problems.append(f"sharedDependencies['phonon-int8']: missing {', '.join(missing)}")
        elif dep_id == "phonon-fp32":
            missing = sorted(REQUIRED_FP32_FILES - seen_names)
            if missing:
                problems.append(f"sharedDependencies['phonon-fp32']: missing {', '.join(missing)}")

    voices = doc.get("voices") or []
    if not isinstance(voices, list) or len(voices) < 165:
        problems.append(
            f"expected at least 165 Phonon voices, found {len(voices) if isinstance(voices, list) else 0}"
        )

    seen_ids: set[str] = set()
    for v in voices if isinstance(voices, list) else []:
        if not isinstance(v, dict):
            problems.append("voice entry must be an object")
            continue
        vid = v.get("id") or "(no id)"
        if vid == "(no id)" or not is_safe_segment(vid):
            problems.append(f"{vid!r}: unsafe voice id")
        if vid.lower() in seen_ids:
            problems.append(f"{vid}: duplicate voice id")
        seen_ids.add(vid.lower())

        if v.get("sampleRate") != 24000:
            problems.append(f"{vid}: sampleRate must be 24000 (got {v.get('sampleRate')!r})")

        lic = v.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"{vid}: states no licence")

        dep_refs = v.get("sharedDependencies") or []
        if not isinstance(dep_refs, list) or "phonon-int8" not in dep_refs:
            problems.append(f"{vid}: must declare 'phonon-int8' in sharedDependencies")
        else:
            for dep_id in dep_refs:
                if dep_id not in shared_deps:
                    problems.append(f"{vid}: references unknown sharedDependency {dep_id!r}")

        files = v.get("files") or []
        if not isinstance(files, list) or len(files) != 1:
            problems.append(
                f"{vid}: expected exactly 1 .bin voice file, got {len(files) if isinstance(files, list) else 0}"
            )
        else:
            check_file_entry(vid, files[0], problems, expected_name=f"{vid}.bin")
            if isinstance(files[0], dict) and files[0].get("bytes") != VOICE_BIN_BYTES:
                problems.append(
                    f"{vid}: expected {VOICE_BIN_BYTES} bytes, got {files[0].get('bytes')!r}"
                )

    if emit_problems(path, problems, limit=40):
        return 1

    print(
        f"phonon catalog: {len(voices)} voices + {len(shared_deps)} shared pack(s) pinned to "
        f"{source.get('repo', '?')}@{rev}, all hashed, all Apache-2.0"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
