#!/usr/bin/env python3
"""Generate phonon-voices.json — the pinned Apache-2.0 Phonon 31M voice catalog.

    python3 build/gen-phonon-catalog.py [--revision <sha>] [-o phonon-voices.json]

All 165 named voices from gradium/phonon-voices (repackaged as raw 256 KB
float32 [512, 125] prompts in onnx-community/phonon-31m-en-ONNX) plus the
upstream `default` voice (byte-identical to Marlowe) are pinned to an exact
Hugging Face commit SHA with verified 64-hex SHA-256 hashes from git-LFS OIDs
and live-fetched non-LFS blobs (tokenizer.json).

Shared model dependencies:
  - phonon-int8 (default, ~79 MiB): model_int8.onnx + model_int8.onnx_data +
    mimi_decoder.onnx + mimi_decoder.onnx_data + tokenizer.json
  - phonon-fp32 (optional, ~158 MiB): model.onnx + model.onnx_data +
    mimi_decoder.onnx + mimi_decoder.onnx_data + tokenizer.json

External .onnx_data files are listed BEFORE their companion .onnx files so
sequential installs (maxConcurrency=1) never leave a graph without its weights.
"""
import argparse
import datetime
import hashlib
import json
import re
import sys
import unicodedata
import urllib.parse
import urllib.request

REPO = "onnx-community/phonon-31m-en-ONNX"
DEFAULT_REVISION = "56191e76bdb2564dc2e3eef862504172abf748a4"
UPSTREAM_VOICES_REPO = "gradium/phonon-voices"
UPSTREAM_VOICES_REVISION = "48cc4f312168a83651a71485b58640f09ad4bc36"
UA = {"User-Agent": "VibeSuperTonic-phonon-catalog-generator/1.0"}


def fetch(url: str, timeout: int = 90) -> bytes:
    req = urllib.request.Request(urllib.parse.quote(url, safe=":/?&=%"), headers=UA)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read()


def resolve_url(revision: str, path: str) -> str:
    return f"https://huggingface.co/{REPO}/resolve/{revision}/" + urllib.parse.quote(path)


def blob_url(revision: str, path: str) -> str:
    return f"https://huggingface.co/{REPO}/blob/{revision}/" + urllib.parse.quote(path)


def slugify(name: str) -> str:
    ascii_name = unicodedata.normalize("NFKD", name).encode("ascii", "ignore").decode("ascii").lower()
    slug = re.sub(r"[^a-z0-9]+", "_", ascii_name).strip("_")
    if not slug or slug.startswith("."):
        raise ValueError(f"Cannot derive safe voice slug from {name!r}")
    return slug


def is_safe_segment(value: str) -> bool:
    return (
        bool(value)
        and len(value) <= 128
        and not value.startswith(".")
        and all(c.isalnum() or c in "_-." for c in value)
    )


def file_entry_from_tree(tree_map: dict, revision: str, repo_path: str, local_name: str) -> dict:
    item = tree_map.get(repo_path)
    if item is None:
        raise RuntimeError(f"Required upstream file missing at {REPO}@{revision}: {repo_path}")

    lfs = item.get("lfs") or {}
    sha256 = (lfs.get("oid") or "").lower()
    size = item.get("size") or 0

    if not re.fullmatch(r"[0-9a-f]{64}", sha256):
        raw = fetch(resolve_url(revision, repo_path))
        sha256 = hashlib.sha256(raw).hexdigest()
        size = len(raw)

    if size <= 0:
        raise RuntimeError(f"Invalid size {size} for {repo_path}")
    if not is_safe_segment(local_name):
        raise RuntimeError(f"Unsafe local filename {local_name!r}")

    return {
        "name": local_name,
        "url": resolve_url(revision, repo_path),
        "mirrors": [],
        "sha256": sha256,
        "bytes": int(size),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--revision", default=DEFAULT_REVISION, help="Pinned HF commit SHA")
    ap.add_argument("-o", "--output", default="phonon-voices.json", help="Output catalog path")
    args = ap.parse_args()

    revision = args.revision.strip()
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        sys.stderr.write(f"ERROR: --revision must be a full 40-char commit SHA (got {revision!r})\n")
        return 2

    tree_url = f"https://huggingface.co/api/models/{REPO}/tree/{revision}?recursive=true"
    tree = json.loads(fetch(tree_url).decode("utf-8"))
    tree_map = {item["path"]: item for item in tree if item.get("type") == "file"}

    licence_url = blob_url(revision, "LICENSE-VOICE.txt")
    apache_licence = {
        "name": "Apache-2.0",
        "class": "apache",
        "url": licence_url,
    }

    # Shared model dependencies: always place .onnx_data BEFORE .onnx.
    mimi_data = file_entry_from_tree(tree_map, revision, "onnx/mimi_decoder.onnx_data", "mimi_decoder.onnx_data")
    mimi_onnx = file_entry_from_tree(tree_map, revision, "onnx/mimi_decoder.onnx", "mimi_decoder.onnx")
    tokenizer = file_entry_from_tree(tree_map, revision, "tokenizer.json", "tokenizer.json")

    int8_data = file_entry_from_tree(tree_map, revision, "onnx/model_int8.onnx_data", "model_int8.onnx_data")
    int8_onnx = file_entry_from_tree(tree_map, revision, "onnx/model_int8.onnx", "model_int8.onnx")

    fp32_data = file_entry_from_tree(tree_map, revision, "onnx/model.onnx_data", "model.onnx_data")
    fp32_onnx = file_entry_from_tree(tree_map, revision, "onnx/model.onnx", "model.onnx")

    shared_dependencies = {
        "phonon-int8": {
            "id": "phonon-int8",
            "name": "Phonon 31M Streaming English TTS (INT8 + Mimi FP32)",
            "folder": "phonon",
            "precision": "int8",
            "estimatedRamMb": 150,
            "licence": apache_licence,
            "source": {
                "repo": REPO,
                "revision": revision,
            },
            "files": [int8_data, int8_onnx, mimi_data, mimi_onnx, tokenizer],
        },
        "phonon-fp32": {
            "id": "phonon-fp32",
            "name": "Phonon 31M Streaming English TTS (FP32 + Mimi FP32)",
            "folder": "phonon",
            "precision": "fp32",
            "estimatedRamMb": 260,
            "licence": apache_licence,
            "source": {
                "repo": REPO,
                "revision": revision,
            },
            "files": [fp32_data, fp32_onnx, mimi_data, mimi_onnx, tokenizer],
        },
    }

    voices_jsonl_raw = fetch(resolve_url(revision, "voices/voices.jsonl")).decode("utf-8")
    raw_entries = [json.loads(line) for line in voices_jsonl_raw.splitlines() if line.strip()]

    voices = []
    seen_ids = set()

    # Upstream default voice (voices/default.bin — Marlowe, English US female).
    default_file = file_entry_from_tree(tree_map, revision, "voices/default.bin", "default.bin")
    voices.append({
        "id": "default",
        "upstreamId": "default",
        "name": "Default (Marlowe)",
        "language": "en",
        "locale": "en-us",
        "gender": "female",
        "age": "Young Adult",
        "description": "Default Phonon English voice (Marlowe): warm, bubbly young American voice.",
        "sampleRate": 24000,
        "sharedDependencies": ["phonon-int8"],
        "licence": apache_licence,
        "files": [default_file],
    })
    seen_ids.add("default")

    for entry in raw_entries:
        upstream_id = (entry.get("voice_id") or "").strip()
        repo_path = (entry.get("filename") or "").strip()
        display_name = (entry.get("name") or "").strip()
        if not upstream_id or not repo_path or not display_name:
            raise RuntimeError(f"Incomplete voices.jsonl entry: {entry!r}")

        slug = slugify(display_name)
        if slug in seen_ids:
            slug = f"{slug}_{upstream_id.lower()}"
        if not is_safe_segment(slug):
            raise RuntimeError(f"Derived unsafe voice id {slug!r} for {display_name!r}")
        if slug in seen_ids:
            raise RuntimeError(f"Duplicate voice id {slug!r}")
        seen_ids.add(slug)

        voice_file = file_entry_from_tree(tree_map, revision, repo_path, f"{slug}.bin")
        voices.append({
            "id": slug,
            "upstreamId": upstream_id,
            "name": display_name,
            "language": "en",
            "locale": (entry.get("locale") or "en-us").strip().lower(),
            "gender": (entry.get("gender") or "").strip().lower(),
            "age": (entry.get("age") or "").strip(),
            "description": (entry.get("description") or "").strip(),
            "sampleRate": 24000,
            "sharedDependencies": ["phonon-int8"],
            "licence": apache_licence,
            "files": [voice_file],
        })

    catalog = {
        "version": "1",
        "source": {
            "repo": REPO,
            "revision": revision,
            "voicesRepo": UPSTREAM_VOICES_REPO,
            "voicesRevision": UPSTREAM_VOICES_REVISION,
            "generated": datetime.date.today().isoformat(),
            "licence": "Apache-2.0",
        },
        "sharedDependencies": shared_dependencies,
        "voices": voices,
    }

    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(catalog, f, indent=2, ensure_ascii=False)
        f.write("\n")

    print(
        f"Generated {args.output}: {len(voices)} voices + {len(shared_dependencies)} shared packs "
        f"pinned to {REPO}@{revision}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
