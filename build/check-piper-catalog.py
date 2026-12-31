#!/usr/bin/env python3
"""Check a generated piper-voices.json before it ships.

    python3 build/check-piper-catalog.py piper-voices.json

Called by build/pack-tar.sh as assertion 3b, and runnable by hand.
"""
from __future__ import annotations

from pathlib import Path
import sys

sys.dont_write_bytecode = True

_BUILD_DIR = str(Path(__file__).resolve().parent)
if _BUILD_DIR not in sys.path:
    sys.path.insert(0, _BUILD_DIR)

from catalog_check_lib import (  # noqa: E402
    check_file_entry,
    emit_problems,
    is_safe_segment,
    load_catalog_json,
)

SUPPORTED_PHONEME_TYPES = {"espeak", "phonikud"}
PHONIKUD_REQUIRED_FILES = {"phonikud-1.0.int8.onnx", "tokenizer.json"}


def main() -> int:
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    doc, _, rc = load_catalog_json(path)
    if doc is None:
        return rc

    voices = doc.get("voices") or []
    shared_deps = doc.get("sharedDependencies") or {}
    problems: list[str] = []

    if not isinstance(shared_deps, dict):
        problems.append("sharedDependencies must be a JSON object")
        shared_deps = {}

    for dep_id, dep in shared_deps.items():
        if not isinstance(dep, dict):
            problems.append(f"sharedDependencies[{dep_id!r}]: must be an object")
            continue
        folder = dep.get("folder") or ""
        if not is_safe_segment(folder):
            problems.append(
                f"sharedDependencies[{dep_id!r}]: folder {folder!r} is not a safe directory name"
            )
        dep_licence = dep.get("licence") or {}
        if not (dep_licence.get("name") or "").strip():
            problems.append(f"sharedDependencies[{dep_id!r}]: states no licence")
        dep_files = dep.get("files") or []
        if not isinstance(dep_files, list) or not dep_files:
            problems.append(f"sharedDependencies[{dep_id!r}]: lists no files")
            dep_files = []
        dep_file_names: set[str] = set()
        for f in dep_files:
            fname = check_file_entry(f"shared:{dep_id}", f, problems)
            if fname in dep_file_names:
                problems.append(f"sharedDependencies[{dep_id!r}]: duplicate file {fname!r}")
            dep_file_names.add(fname)
        if dep_id.lower() == "phonikud":
            if folder != "phonikud":
                problems.append(
                    f"sharedDependencies[{dep_id!r}]: folder must be 'phonikud' (got {folder!r}) "
                    "to match PhonikudAssets.FolderName"
                )
            missing = sorted(PHONIKUD_REQUIRED_FILES - dep_file_names)
            if missing:
                problems.append(
                    f"sharedDependencies[{dep_id!r}]: missing required Phonikud file(s): {', '.join(missing)}"
                )

    if not isinstance(voices, list) or not voices:
        problems.append("the catalog lists no voices")
        voices = []

    seen: set[str] = set()
    phonikud_count = 0
    for v in voices:
        if not isinstance(v, dict):
            problems.append("voice entry must be an object")
            continue
        vid = v.get("id") or "(no id)"

        # Same rule as StorePath.IsSafeVoiceId: letters, digits, and _-. only.
        if vid == "(no id)" or not is_safe_segment(vid):
            problems.append(
                f"{vid!r}: is not a voice id — it names a directory under the store, "
                "and `voice remove` deletes that directory recursively"
            )

        if vid in seen:
            problems.append(f"{vid}: appears twice; two rows would share one directory")
        seen.add(vid)

        files = v.get("files") or []
        if not isinstance(files, list) or len(files) != 2:
            problems.append(
                f"{vid}: has {len(files) if isinstance(files, list) else 0} files, "
                "expected the .onnx and its .onnx.json"
            )
            files = files if isinstance(files, list) else []

        for f in files:
            check_file_entry(vid, f, problems, expected_stem=vid)

        licence = v.get("licence") or {}
        if not (licence.get("name") or "").strip():
            problems.append(f"{vid}: states no licence, and the download gate has nothing to show")

        phoneme_type = str(v.get("phonemeType", "espeak")).strip().lower()
        if phoneme_type not in SUPPORTED_PHONEME_TYPES:
            problems.append(
                f"{vid}: unsupported phonemeType {phoneme_type!r} "
                f"(expected one of {sorted(SUPPORTED_PHONEME_TYPES)})"
            )

        espeak_voice = (v.get("espeakVoice") or "").strip()
        dep_refs = v.get("sharedDependencies") or []
        if not isinstance(dep_refs, list):
            problems.append(f"{vid}: sharedDependencies must be a list")
            dep_refs = []
        for dep_id in dep_refs:
            if dep_id not in shared_deps:
                problems.append(f"{vid}: references unknown sharedDependency {dep_id!r}")

        if phoneme_type == "espeak":
            if not espeak_voice:
                problems.append(f"{vid}: names no espeakVoice, so nothing can check it phonemises")
        elif phoneme_type == "phonikud":
            phonikud_count += 1
            if espeak_voice:
                problems.append(
                    f"{vid}: phonikud voice must not set espeakVoice ({espeak_voice!r}); "
                    "Phonikud voices must never invoke espeak-ng"
                )
            if "phonikud" not in dep_refs:
                problems.append(
                    f"{vid}: phonikud voice must declare 'phonikud' in sharedDependencies"
                )

        speakers = v.get("speakers")
        names = v.get("speakerNames") or []
        if isinstance(speakers, int) and speakers > 1 and len(names) != speakers:
            problems.append(
                f"{vid}: claims {speakers} speakers but names {len(names)}; "
                "the picker indexes that list by sid"
            )

    if emit_problems(path, problems, limit=None):
        return 1

    source = doc.get("source") or {}
    extra = (
        f" ({phonikud_count} phonikud, {len(shared_deps)} shared dep(s))"
        if phonikud_count or shared_deps
        else ""
    )
    print(
        f"catalog: {len(voices)} voices{extra} pinned to "
        f"{source.get('repo', '?')}@{source.get('revision', '?')}, "
        "all hashed, all stating a licence"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
