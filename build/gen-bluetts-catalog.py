#!/usr/bin/env python3
"""Generate bluetts-voices.json — the pinned BlueTTS V3 voice & pack catalog.

    python3 build/gen-bluetts-catalog.py [-o bluetts-voices.json]

Pins exact Hugging Face commit SHAs for:
  - notmax123/BlueV3-onnx  (15 built-in voices, 4 synthesis graphs, optional FP32
                            vector estimator, optional Stage 4B reference_encoder,
                            and permissive Apache-2.0/BSD/MIT polyg2p_data_nolex/)
  - notmax123/RenikudPlus  (optional on-demand Hebrew G2P model_int8.onnx, Apache-2.0)

ZERO CC-BY-SA files: de.lex and it.lex are explicitly excluded.
"""
import argparse
import datetime
import hashlib
import json
import re
import sys
import urllib.parse
import urllib.request

BLUEV3_REPO = "notmax123/BlueV3-onnx"
BLUEV3_REVISION = "e9fbcd90b01e0f265c176ce00533bb14fc329944"

RENIKUD_REPO = "notmax123/RenikudPlus"
RENIKUD_REVISION = "679c56ca449d41873fb8ff7711ddf7563d28198f"

UA = {"User-Agent": "VibeSuperTonic-bluetts-catalog-generator/1.0"}

# 15 built-in BlueV3 voices (LibriTTS-R speakers, CC BY 4.0) with genders.
VOICE_META = [
    ("adam",     "Adam",     "male",   "Warm, steady male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("ariel",    "Ariel",    "male",   "Clear, balanced voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("daniel",   "Daniel",   "male",   "Natural conversational male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("david",    "David",    "male",   "Deep, calm male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("emma",     "Emma",     "female", "Warm, bright female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("ethan",    "Ethan",    "male",   "Crisp, articulate male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("jonathan", "Jonathan", "male",   "Smooth narrative male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("lily",     "Lily",     "female", "Light, clear female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("maya",     "Maya",     "female", "Natural expressive female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("michael",  "Michael",  "male",   "Measured, informative male voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("noa",      "Noa",      "female", "Clean modern female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("sara",     "Sara",     "female", "Gentle, articulate female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("shira",    "Shira",    "female", "Fluent, lively female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("tamar",    "Tamar",    "female", "Steady, clear female voice (multilingual HE/EN/ES/IT/DE/RU)."),
    ("yael",     "Yael",     "female", "Natural, friendly female voice (multilingual HE/EN/ES/IT/DE/RU)."),
]

# Permissive Apache-2.0 / BSD-2-Clause / MIT files ONLY — zero CC-BY-SA (de.lex / it.lex forbidden).
POLYG2P_NOLEX_FILES = [
    "en.lex",
    "en.g2p",
    "en-large.g2p",
    "ru_accents.lex",
    "ru_homographs.lex",
    "ru_suffix.lex",
    "ru_yo.lex",
    "ru_yo_homographs.lex",
]

SUPPORTED_LANGS = ["he", "en", "es", "it", "de", "ru"]


def fetch(url: str, timeout: int = 90) -> bytes:
    req = urllib.request.Request(urllib.parse.quote(url, safe=":/?&=%"), headers=UA)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read()


def resolve_url(repo: str, revision: str, path: str) -> str:
    return f"https://huggingface.co/{repo}/resolve/{revision}/" + urllib.parse.quote(path)


def blob_url(repo: str, revision: str, path: str) -> str:
    return f"https://huggingface.co/{repo}/blob/{revision}/" + urllib.parse.quote(path)


def file_entry_from_tree(tree_map: dict, repo: str, revision: str, repo_path: str, local_rel: str) -> dict:
    item = tree_map.get(repo_path)
    if item is None:
        raise RuntimeError(f"Required upstream file missing at {repo}@{revision}: {repo_path}")

    lfs = item.get("lfs") or {}
    sha256 = (lfs.get("oid") or "").lower()
    size = item.get("size") or 0

    if not re.fullmatch(r"[0-9a-f]{64}", sha256):
        raw = fetch(resolve_url(repo, revision, repo_path))
        sha256 = hashlib.sha256(raw).hexdigest()
        size = len(raw)

    if size <= 0:
        raise RuntimeError(f"Invalid size {size} for {repo}:{repo_path}")

    return {
        "name": local_rel,
        "url": resolve_url(repo, revision, repo_path),
        "mirrors": [],
        "sha256": sha256,
        "bytes": int(size),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--bluev3-revision", default=BLUEV3_REVISION, help="Pinned BlueV3-onnx commit SHA")
    ap.add_argument("--renikud-revision", default=RENIKUD_REVISION, help="Pinned RenikudPlus commit SHA")
    ap.add_argument("-o", "--output", default="bluetts-voices.json", help="Output catalog path")
    args = ap.parse_args()

    bv_rev = args.bluev3_revision.strip()
    rk_rev = args.renikud_revision.strip()
    for label, rev in (("bluev3-revision", bv_rev), ("renikud-revision", rk_rev)):
        if not re.fullmatch(r"[0-9a-f]{40}", rev):
            sys.stderr.write(f"ERROR: --{label} must be a 40-char commit SHA (got {rev!r})\n")
            return 2

    bv_tree = json.loads(fetch(f"https://huggingface.co/api/models/{BLUEV3_REPO}/tree/{bv_rev}?recursive=true").decode("utf-8"))
    bv_map = {item["path"]: item for item in bv_tree if item.get("type") == "file"}

    rk_tree = json.loads(fetch(f"https://huggingface.co/api/models/{RENIKUD_REPO}/tree/{rk_rev}?recursive=true").decode("utf-8"))
    rk_map = {item["path"]: item for item in rk_tree if item.get("type") == "file"}

    lic_url = blob_url(BLUEV3_REPO, bv_rev, "LICENSES.md")
    core_licence = {
        "name": "MIT + BigScience OpenRAIL-M (vocoder) + Apache-2.0/BSD/MIT (polyg2p data)",
        "class": "openrail-m",
        "url": lic_url,
    }
    voice_licence = {
        "name": "CC BY 4.0 (LibriTTS-R voices) + BigScience OpenRAIL-M (vocoder)",
        "class": "openrail-m",
        "url": lic_url,
    }
    hebrew_licence = {
        "name": "Apache-2.0 (notmax123/RenikudPlus)",
        "class": "apache",
        "url": blob_url(RENIKUD_REPO, rk_rev, "LICENSE"),
    }
    cloner_licence = {
        "name": "MIT (BlueTTS reference_encoder)",
        "class": "mit",
        "url": lic_url,
    }

    shared_base = [
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/duration_predictor_style.onnx", "duration_predictor_style.onnx"),
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/text_encoder.onnx", "text_encoder.onnx"),
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/vocoder.onnx", "vocoder.onnx"),
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/tts.json", "tts.json"),
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/vocab.json", "vocab.json"),
    ]
    polyg2p_nolex = [
        file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, f"frontend/polyg2p_data_nolex/{fname}", f"polyg2p_data/{fname}")
        for fname in POLYG2P_NOLEX_FILES
    ]

    vf_int8 = file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/vector_estimator.int8.onnx", "vector_estimator.int8.onnx")
    vf_fp32 = file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/vector_estimator.onnx", "vector_estimator.onnx")
    ref_enc = file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, "onnx/reference_encoder.onnx", "reference_encoder.onnx")
    renikud_int8 = file_entry_from_tree(rk_map, RENIKUD_REPO, rk_rev, "model_int8.onnx", "renikud/model_int8.onnx")

    shared_dependencies = {
        "bluetts-int8": {
            "id": "bluetts-int8",
            "name": "BlueTTS V3 Core (INT8 flow + Vocoder + permissive polyg2p data)",
            "folder": "bluetts",
            "precision": "int8",
            "estimatedRamMb": 475,
            "licence": core_licence,
            "source": {"repo": BLUEV3_REPO, "revision": bv_rev},
            "files": shared_base + [vf_int8] + polyg2p_nolex,
        },
        "bluetts-fp32": {
            "id": "bluetts-fp32",
            "name": "BlueTTS V3 Core (FP32 flow + Vocoder + permissive polyg2p data)",
            "folder": "bluetts",
            "precision": "fp32",
            "estimatedRamMb": 720,
            "licence": core_licence,
            "source": {"repo": BLUEV3_REPO, "revision": bv_rev},
            "files": shared_base + [vf_fp32] + polyg2p_nolex,
        },
        "bluetts-hebrew": {
            "id": "bluetts-hebrew",
            "name": "RenikudPlus Hebrew G2P (INT8, on-demand for Hebrew BlueTTS)",
            "folder": "bluetts",
            "precision": "int8",
            "estimatedRamMb": 350,
            "licence": hebrew_licence,
            "source": {"repo": RENIKUD_REPO, "revision": rk_rev},
            "files": [renikud_int8],
        },
        "bluetts-cloner": {
            "id": "bluetts-cloner",
            "name": "BlueTTS V3 Offline Voice Cloner (reference_encoder.onnx)",
            "folder": "bluetts",
            "precision": "fp32",
            "estimatedRamMb": 300,
            "licence": cloner_licence,
            "source": {"repo": BLUEV3_REPO, "revision": bv_rev},
            "files": [ref_enc],
        },
    }

    voices = []
    for vid, display_name, gender, desc in VOICE_META:
        vfile = file_entry_from_tree(bv_map, BLUEV3_REPO, bv_rev, f"voices/{vid}.json", f"{vid}.json")
        voices.append({
            "id": vid,
            "name": display_name,
            "language": "en",
            "languages": SUPPORTED_LANGS,
            "gender": gender,
            "description": desc,
            "sampleRate": 44100,
            "sharedDependencies": ["bluetts-int8"],
            "licence": voice_licence,
            "files": [vfile],
        })

    catalog = {
        "version": "1",
        "source": {
            "repo": BLUEV3_REPO,
            "revision": bv_rev,
            "renikudRepo": RENIKUD_REPO,
            "renikudRevision": rk_rev,
            "generated": datetime.date.today().isoformat(),
            "licence": "MIT + BigScience OpenRAIL-M (vocoder) + CC BY 4.0 (voices) + Apache-2.0 (RenikudPlus / polyg2p)",
        },
        "sharedDependencies": shared_dependencies,
        "voices": voices,
    }

    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(catalog, f, indent=2, ensure_ascii=False)
        f.write("\n")

    print(
        f"Generated {args.output}: {len(voices)} voices + {len(shared_dependencies)} shared packs "
        f"pinned to {BLUEV3_REPO}@{bv_rev} and {RENIKUD_REPO}@{rk_rev}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
