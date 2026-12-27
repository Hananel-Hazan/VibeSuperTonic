#!/usr/bin/env python3
"""Check a generated bluetts-voices.json before it ships.

    python3 build/check-bluetts-catalog.py bluetts-voices.json

Verifies every security, integrity, and licensing invariant:
  * Valid JSON object with pinned 40-char commit SHAs for both BlueV3-onnx and
    RenikudPlus (zero floating main/master/HEAD URLs).
  * Required shared packs (`bluetts-int8`, `bluetts-fp32`, `bluetts-hebrew`,
    `bluetts-cloner`) with all core graphs, permissive `polyg2p_data/` files,
    `renikud/model_int8.onnx`, and `reference_encoder.onnx`.
  * ZERO CC-BY-SA contamination: explicitly rejects `de.lex`, `it.lex`,
    `sefaria_pointed_lk.py`, `homograph_lk.py`, or any `cc-by-sa` licence string.
  * Exactly 15 built-in 44.1 kHz voices, safe IDs, 64-hex SHA-256s, positive
    byte sizes, HTTPS URLs, and clear OpenRAIL-M / CC-BY-4.0 licence disclosures.
"""
import json
import re
import sys

HEX64 = re.compile(r"^[0-9a-f]{64}$")
HEX40 = re.compile(r"^[0-9a-f]{40}$")
FLOATING_REFS = ("/resolve/main/", "/resolve/master/", "/resolve/HEAD/")

FORBIDDEN_CC_BY_SA_FILES = {
    "de.lex",
    "it.lex",
    "sefaria_pointed_lk.py",
    "homograph_lk.py",
}

REQUIRED_BASE_FILES = {
    "duration_predictor_style.onnx",
    "text_encoder.onnx",
    "vocoder.onnx",
    "tts.json",
    "vocab.json",
    "polyg2p_data/en.lex",
    "polyg2p_data/en.g2p",
    "polyg2p_data/en-large.g2p",
    "polyg2p_data/ru_accents.lex",
    "polyg2p_data/ru_homographs.lex",
    "polyg2p_data/ru_suffix.lex",
    "polyg2p_data/ru_yo.lex",
    "polyg2p_data/ru_yo_homographs.lex",
}

REQUIRED_PACKS = {
    "bluetts-int8": REQUIRED_BASE_FILES | {"vector_estimator.int8.onnx"},
    "bluetts-fp32": REQUIRED_BASE_FILES | {"vector_estimator.onnx"},
    "bluetts-hebrew": {"renikud/model_int8.onnx"},
    "bluetts-cloner": {"reference_encoder.onnx"},
}

EXPECTED_VOICES = {
    "adam", "ariel", "daniel", "david", "emma", "ethan", "jonathan",
    "lily", "maya", "michael", "noa", "sara", "shira", "tamar", "yael",
}


def is_safe_segment(value: str) -> bool:
    return (
        isinstance(value, str)
        and bool(value)
        and len(value) <= 128
        and value == value.strip()
        and not value.startswith(".")
        and all(c.isalnum() or c in "_-." for c in value)
    )


def is_safe_relpath(value: str) -> bool:
    if not isinstance(value, str) or not value or value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return 1 <= len(parts) <= 3 and all(is_safe_segment(p) and p not in (".", "..") for p in parts)


def check_file_entry(owner: str, f: dict, problems: list[str], expected_name: str | None = None, allow_subdir: bool = False) -> None:
    if not isinstance(f, dict):
        problems.append(f"{owner}: file entry must be an object")
        return

    name = f.get("name") or "(no name)"
    ok_name = is_safe_relpath(name) if allow_subdir else is_safe_segment(name)
    if name == "(no name)" or not ok_name:
        problems.append(f"{owner}/{name}: unsafe file name")

    base = name.rsplit("/", 1)[-1].lower()
    if base in FORBIDDEN_CC_BY_SA_FILES:
        problems.append(f"{owner}/{name}: forbidden CC-BY-SA file {base!r} must never appear in bluetts-voices.json")

    if expected_name is not None and name != expected_name:
        problems.append(f"{owner}/{name}: expected file name {expected_name!r}")

    if not HEX64.match((f.get("sha256") or "").lower()):
        problems.append(f"{owner}/{name}: missing or invalid sha256")

    url = f.get("url") or ""
    if not isinstance(url, str) or not url.startswith("https://"):
        problems.append(f"{owner}/{name}: non-https url")
    for ref in FLOATING_REFS:
        if ref in url:
            problems.append(f"{owner}/{name}: url points at floating {ref} instead of pinned commit")
    if "/polyg2p_data/" in url and "/polyg2p_data_nolex/" not in url:
        problems.append(f"{owner}/{name}: url must fetch from polyg2p_data_nolex/ (not CC-BY-SA polyg2p_data/)")

    for mirror in f.get("mirrors") or []:
        if not isinstance(mirror, str) or not mirror.startswith("https://"):
            problems.append(f"{owner}/{name}: non-https mirror url {mirror!r}")
        else:
            for ref in FLOATING_REFS:
                if ref in mirror:
                    problems.append(f"{owner}/{name}: mirror points at floating {ref}")

    size = f.get("bytes")
    if not isinstance(size, int) or size <= 0:
        problems.append(f"{owner}/{name}: invalid byte size {size!r}")


def main() -> int:
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    try:
        raw_text = open(path, encoding="utf-8").read()
        doc = json.loads(raw_text)
    except Exception as e:
        sys.stderr.write(f"{path} is not readable JSON: {e}\n")
        return 1

    if not isinstance(doc, dict):
        sys.stderr.write(f"{path}: root must be a JSON object\n")
        return 1

    problems: list[str] = []

    if "cc-by-sa" in raw_text.lower() or "cc by-sa" in raw_text.lower():
        problems.append("catalog contains forbidden CC-BY-SA reference")

    source = doc.get("source") or {}
    rev = (source.get("revision") or "").strip()
    rk_rev = (source.get("renikudRevision") or "").strip()
    if not HEX40.match(rev.lower()):
        problems.append(f"source.revision must be a 40-char commit SHA (got {rev!r})")
    if not HEX40.match(rk_rev.lower()):
        problems.append(f"source.renikudRevision must be a 40-char commit SHA (got {rk_rev!r})")

    shared_deps = doc.get("sharedDependencies") or {}
    if not isinstance(shared_deps, dict):
        problems.append("sharedDependencies must be a JSON object")
        shared_deps = {}

    for req_id in REQUIRED_PACKS:
        if req_id not in shared_deps:
            problems.append(f"sharedDependencies missing required pack {req_id!r}")

    for dep_id, dep in shared_deps.items():
        if not isinstance(dep, dict):
            problems.append(f"sharedDependencies[{dep_id!r}]: must be an object")
            continue
        folder = dep.get("folder") or ""
        if folder != "bluetts":
            problems.append(f"sharedDependencies[{dep_id!r}]: folder must be 'bluetts' (got {folder!r})")
        lic = dep.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"sharedDependencies[{dep_id!r}]: states no licence")
        if dep_id in ("bluetts-int8", "bluetts-fp32") and "openrail" not in (lic.get("name") or "").lower():
            problems.append(f"sharedDependencies[{dep_id!r}]: must disclose BigScience OpenRAIL-M vocoder licence")
        dep_files = dep.get("files") or []
        if not isinstance(dep_files, list) or not dep_files:
            problems.append(f"sharedDependencies[{dep_id!r}]: lists no files")
            continue
        seen_names = set()
        for f in dep_files:
            check_file_entry(f"shared:{dep_id}", f, problems, allow_subdir=True)
            fname = f.get("name") if isinstance(f, dict) else ""
            if fname in seen_names:
                problems.append(f"sharedDependencies[{dep_id!r}]: duplicate file {fname!r}")
            seen_names.add(fname)
        if dep_id in REQUIRED_PACKS:
            missing = sorted(REQUIRED_PACKS[dep_id] - seen_names)
            if missing:
                problems.append(f"sharedDependencies[{dep_id!r}]: missing {', '.join(missing)}")

    voices = doc.get("voices") or []
    if not isinstance(voices, list) or len(voices) != len(EXPECTED_VOICES):
        problems.append(f"expected {len(EXPECTED_VOICES)} built-in BlueTTS voices, found {len(voices) if isinstance(voices, list) else 0}")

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

        if v.get("sampleRate") != 44100:
            problems.append(f"{vid}: sampleRate must be 44100 (got {v.get('sampleRate')!r})")

        lic = v.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"{vid}: states no licence")

        dep_refs = v.get("sharedDependencies") or []
        if not isinstance(dep_refs, list) or "bluetts-int8" not in dep_refs:
            problems.append(f"{vid}: must declare 'bluetts-int8' in sharedDependencies")
        else:
            for dep_id in dep_refs:
                if dep_id not in shared_deps:
                    problems.append(f"{vid}: references unknown sharedDependency {dep_id!r}")

        files = v.get("files") or []
        if not isinstance(files, list) or len(files) != 1:
            problems.append(f"{vid}: expected exactly 1 .json voice file, got {len(files) if isinstance(files, list) else 0}")
        else:
            check_file_entry(vid, files[0], problems, expected_name=f"{vid}.json")

    missing_voices = sorted(EXPECTED_VOICES - seen_ids)
    if missing_voices:
        problems.append(f"missing built-in BlueTTS voices: {', '.join(missing_voices)}")

    if problems:
        sys.stderr.write(f"{path}: {len(problems)} problem(s)\n")
        for p in problems[:40]:
            sys.stderr.write(f"  {p}\n")
        if len(problems) > 40:
            sys.stderr.write(f"  ... and {len(problems) - 40} more\n")
        return 1

    print(
        f"bluetts catalog: {len(voices)} voices + {len(shared_deps)} shared packs pinned to "
        f"{source.get('repo', '?')}@{rev[:10]} + {source.get('renikudRepo', '?')}@{rk_rev[:10]}, "
        "all hashed, zero CC-BY-SA"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
