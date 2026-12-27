#!/usr/bin/env python3
"""Generate kokoro-voices.json — the pinned Kokoro 82M (timestamped) voice & model catalog.

    python3 build/gen-kokoro-catalog.py [-o kokoro-voices.json]

All model weights, per-voice .bin style packs, and optional/CJK lexicon tables
are pinned to immutable upstream commit SHAs with verified SHA-256 hashes and
exact byte lengths (zero floating /resolve/main/ URLs).

Model source: onnx-community/Kokoro-82M-v1.0-ONNX-timestamped (Apache-2.0)
Voice mirror: onnx-community/Kokoro-82M-v1.0-ONNX (Apache-2.0, identical .bin hashes)
Lexicons:
  - en-us / en-gb: hexgrad/misaki (Apache-2.0) — pure-C# English dictionary G2P
  - zh: mozillazg/pinyin-data + mozillazg/phrase-pinyin-data (MIT) — pure-C# Mandarin G2P
  - ja: davidluzgouveia/kanji-data (MIT) — pure-C# Japanese kanji->kana readings
"""
import argparse
import datetime
import json
import sys
import urllib.request

REPO = "onnx-community/Kokoro-82M-v1.0-ONNX-timestamped"
REVISION = "dd4401a9add81ac692d20e240d22ec9dda82cc29"

MIRROR_REPO = "onnx-community/Kokoro-82M-v1.0-ONNX"
MIRROR_REVISION = "1939ad2a8e416c0acfeecc08a694d14ef25f2231"

UA = {"User-Agent": "VibeSuperTonic-kokoro-catalog/1.0"}

APACHE_MODEL_LICENCE = {
    "name": "Apache-2.0 (Kokoro 82M v1.0 Timestamped ONNX)",
    "class": "apache",
    "url": "https://huggingface.co/onnx-community/Kokoro-82M-v1.0-ONNX-timestamped",
}

APACHE_VOICE_LICENCE = {
    "name": "Apache-2.0 (Kokoro 82M v1.0)",
    "class": "apache",
    "url": "https://huggingface.co/hexgrad/Kokoro-82M",
}

# Language metadata keyed by the first letter of Kokoro voice ids.
# NOTE: espeakVoice names exact espeak-ng voice files verified against
# espeak_SetVoiceByName on the shipped 1.52.0-229-g724808c5 build:
#   - British English uses "en" (espeak_SetVoiceByName("en-gb") returns EE_NOT_FOUND)
#   - French uses "fr" (espeak_SetVoiceByName("fr-fr") returns EE_NOT_FOUND)
#   - zh and ja NEVER use espeak-ng (phonemizer = "cjk-dict", espeakVoice = "").
LANG_TABLE = {
    "a": {
        "code": "en_US",
        "kokoro": "en-us",
        "english": "English",
        "native": "English",
        "country": "United States",
        "phonemizer": "espeak",
        "espeakVoice": "en-us",
        "lexicon": "en-us",
    },
    "b": {
        "code": "en_GB",
        "kokoro": "en-gb",
        "english": "English",
        "native": "English",
        "country": "United Kingdom",
        "phonemizer": "espeak",
        "espeakVoice": "en",
        "lexicon": "en-gb",
    },
    "e": {
        "code": "es_ES",
        "kokoro": "es",
        "english": "Spanish",
        "native": "Español",
        "country": "Spain",
        "phonemizer": "espeak",
        "espeakVoice": "es",
        "lexicon": "",
    },
    "f": {
        "code": "fr_FR",
        "kokoro": "fr-fr",
        "english": "French",
        "native": "Français",
        "country": "France",
        "phonemizer": "espeak",
        "espeakVoice": "fr",
        "lexicon": "",
    },
    "h": {
        "code": "hi_IN",
        "kokoro": "hi",
        "english": "Hindi",
        "native": "हिन्दी",
        "country": "India",
        "phonemizer": "espeak",
        "espeakVoice": "hi",
        "lexicon": "",
    },
    "i": {
        "code": "it_IT",
        "kokoro": "it",
        "english": "Italian",
        "native": "Italiano",
        "country": "Italy",
        "phonemizer": "espeak",
        "espeakVoice": "it",
        "lexicon": "",
    },
    "j": {
        "code": "ja_JP",
        "kokoro": "ja",
        "english": "Japanese",
        "native": "日本語",
        "country": "Japan",
        "phonemizer": "cjk-dict",
        "espeakVoice": "",
        "lexicon": "ja",
    },
    "p": {
        "code": "pt_BR",
        "kokoro": "pt-br",
        "english": "Portuguese",
        "native": "Português",
        "country": "Brazil",
        "phonemizer": "espeak",
        "espeakVoice": "pt-br",
        "lexicon": "",
    },
    "z": {
        "code": "zh_CN",
        "kokoro": "zh",
        "english": "Chinese",
        "native": "中文",
        "country": "China",
        "phonemizer": "cjk-dict",
        "espeakVoice": "",
        "lexicon": "zh",
    },
}

# Quality grades from upstream hexgrad/Kokoro-82M VOICES.md.
VOICE_GRADES = {
    "af_heart": "A",
    "af_alloy": "C",
    "af_aoede": "C+",
    "af_bella": "A-",
    "af_jessica": "D",
    "af_kore": "C+",
    "af_nicole": "B-",
    "af_nova": "C",
    "af_river": "D",
    "af_sarah": "C+",
    "af_sky": "C-",
    "am_adam": "F+",
    "am_echo": "D",
    "am_eric": "D",
    "am_fenrir": "C+",
    "am_liam": "D",
    "am_michael": "C+",
    "am_onyx": "D",
    "am_puck": "C+",
    "am_santa": "D-",
    "bf_alice": "D",
    "bf_emma": "B-",
    "bf_isabella": "C",
    "bf_lily": "D",
    "bm_daniel": "D",
    "bm_fable": "C",
    "bm_george": "C",
    "bm_lewis": "D+",
    "ef_dora": "D",
    "em_alex": "D",
    "em_santa": "D",
    "ff_siwis": "B-",
    "hf_alpha": "C",
    "hf_beta": "C",
    "hm_omega": "C",
    "hm_psi": "C",
    "if_sara": "C",
    "im_nicola": "C",
    "jf_alpha": "C+",
    "jf_gongitsune": "C",
    "jf_nezumi": "C-",
    "jf_tebukuro": "C",
    "jm_kumo": "C-",
    "pf_dora": "D",
    "pm_alex": "D",
    "pm_santa": "D",
    "zf_xiaobei": "D",
    "zf_xiaoni": "D",
    "zf_xiaoxiao": "D",
    "zf_xiaoyi": "D",
    "zm_yunjian": "D",
    "zm_yunxi": "D",
    "zm_yunxia": "D",
    "zm_yunyang": "D",
}

# Pinned permissive lexicon packs stored under models/kokoro/lexicons/.
LEXICONS = {
    "en-us": {
        "id": "en-us",
        "name": "Kokoro US English dictionary (Misaki Gold)",
        "language": "en-us",
        "required": False,
        "licence": {
            "name": "Apache-2.0 (hexgrad/misaki)",
            "class": "apache",
            "url": "https://github.com/hexgrad/misaki",
        },
        "files": [
            {
                "name": "us_gold.json",
                "url": "https://raw.githubusercontent.com/hexgrad/misaki/fba1236595f2d2bf21d414ba6e57d25256afada3/misaki/data/us_gold.json",
                "mirrors": [],
                "sha256": "dc414872a49a28ae6c141463d502fd945f3b2fde040484fdc47d00cc4612686f",
                "bytes": 3000469,
            },
        ],
    },
    "en-gb": {
        "id": "en-gb",
        "name": "Kokoro UK English dictionary (Misaki Gold)",
        "language": "en-gb",
        "required": False,
        "licence": {
            "name": "Apache-2.0 (hexgrad/misaki)",
            "class": "apache",
            "url": "https://github.com/hexgrad/misaki",
        },
        "files": [
            {
                "name": "gb_gold.json",
                "url": "https://raw.githubusercontent.com/hexgrad/misaki/fba1236595f2d2bf21d414ba6e57d25256afada3/misaki/data/gb_gold.json",
                "mirrors": [],
                "sha256": "29e62f4b60261c88f7f3c2c7811ca3825978948090b72d2b27d565b729282f71",
                "bytes": 2838552,
            },
        ],
    },
    "zh": {
        "id": "zh",
        "name": "Kokoro Mandarin Chinese pinyin lexicon (pinyin-data + phrase-pinyin-data)",
        "language": "zh",
        "required": True,
        "licence": {
            "name": "MIT (mozillazg/pinyin-data & phrase-pinyin-data)",
            "class": "public",
            "url": "https://github.com/mozillazg/pinyin-data",
        },
        "files": [
            {
                "name": "zh_pinyin.txt",
                "url": "https://raw.githubusercontent.com/mozillazg/pinyin-data/5294a278fbb187bd8fe966b7e83151e0416f22b3/pinyin.txt",
                "mirrors": [],
                "sha256": "5242bb4fb1efe352a9eeda8276c00cb6a503560f2c4a579382e9e2691e9846dc",
                "bytes": 985564,
            },
            {
                "name": "zh_phrases.txt",
                "url": "https://raw.githubusercontent.com/mozillazg/phrase-pinyin-data/99b9fa87503f6598c94dd7c083c170b71675410b/pinyin.txt",
                "mirrors": [],
                "sha256": "8dc18f4d07772759d8a96ca3a0882d5aa8b5db012fe654c71ed5e48a6a457aa8",
                "bytes": 1257452,
            },
        ],
    },
    "ja": {
        "id": "ja",
        "name": "Kokoro Japanese kanji reading lexicon (Jouyou Kanji)",
        "language": "ja",
        "required": True,
        "licence": {
            "name": "MIT (davidluzgouveia/kanji-data)",
            "class": "public",
            "url": "https://github.com/davidluzgouveia/kanji-data",
        },
        "files": [
            {
                "name": "ja_kanji.json",
                "url": "https://raw.githubusercontent.com/davidluzgouveia/kanji-data/00fd7079c3890f430759536f91aa5e854ec0ca4f/kanji-jouyou.json",
                "mirrors": [],
                "sha256": "af98d524ab5abad0233e78451fae4780c573756952e59f3a4104d03c000661d7",
                "bytes": 984796,
            },
        ],
    },
}


def hf_tree(repo: str, revision: str) -> dict[str, dict]:
    url = f"https://huggingface.co/api/models/{repo}/tree/{revision}?recursive=true"
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=30) as r:
        items = json.loads(r.read().decode("utf-8"))
    return {item["path"]: item for item in items if item.get("type") == "file"}


def hf_resolve(repo: str, revision: str, rel_path: str) -> str:
    return f"https://huggingface.co/{repo}/resolve/{revision}/{rel_path}"


def lfs_sha256(item: dict) -> str:
    lfs = item.get("lfs") or {}
    sha = lfs.get("oid") or ""
    if len(sha) != 64:
        raise RuntimeError(f"Expected 64-hex LFS sha256 for {item.get('path')}, got {sha!r}")
    return sha.lower()


def main() -> int:
    ap = argparse.ArgumentParser(description="Generate pinned kokoro-voices.json catalog.")
    ap.add_argument("--revision", default=REVISION, help="Pinned primary HF commit SHA")
    ap.add_argument("--generated", default=None, help="UTC date stamp YYYY-MM-DD")
    ap.add_argument("-o", "--out", default="kokoro-voices.json")
    args = ap.parse_args()

    generated = args.generated or datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d")

    sys.stderr.write(f"Fetching HF tree {REPO}@{args.revision}...\n")
    primary = hf_tree(REPO, args.revision)
    sys.stderr.write(f"Fetching mirror HF tree {MIRROR_REPO}@{MIRROR_REVISION}...\n")
    mirror = hf_tree(MIRROR_REPO, MIRROR_REVISION)

    fp32_item = primary["onnx/model.onnx"]
    int8_item = primary["onnx/model_quantized.onnx"]

    models = {
        "fp32": {
            "id": "fp32",
            "name": "Kokoro 82M Timestamped (FP32)",
            "fileName": "model.onnx",
            "url": hf_resolve(REPO, args.revision, "onnx/model.onnx"),
            "mirrors": [],
            "sha256": lfs_sha256(fp32_item),
            "bytes": int(fp32_item["size"]),
            "estimatedRamMb": 710,
            "licence": APACHE_MODEL_LICENCE,
        },
        "int8": {
            "id": "int8",
            "name": "Kokoro 82M Timestamped (INT8)",
            "fileName": "model_quantized.onnx",
            "url": hf_resolve(REPO, args.revision, "onnx/model_quantized.onnx"),
            "mirrors": [],
            "sha256": lfs_sha256(int8_item),
            "bytes": int(int8_item["size"]),
            "estimatedRamMb": 220,
            "licence": APACHE_MODEL_LICENCE,
        },
    }

    voices = []
    for path in sorted(primary):
        if not (path.startswith("voices/") and path.endswith(".bin")):
            continue
        vid = path[len("voices/"):-len(".bin")]
        # Skip legacy v0.19 unnamed blend "af.bin" (524288 B); include all 54 v1.0 named voices.
        if "_" not in vid or len(vid) < 4:
            continue

        lang_key = vid[0].lower()
        gender_key = vid[1].lower()
        if lang_key not in LANG_TABLE or gender_key not in ("f", "m"):
            continue

        item = primary[path]
        sha = lfs_sha256(item)
        size = int(item["size"])

        mirrors = []
        m_item = mirror.get(path)
        if m_item is not None and lfs_sha256(m_item) == sha and int(m_item["size"]) == size:
            mirrors.append(hf_resolve(MIRROR_REPO, MIRROR_REVISION, path))

        meta = LANG_TABLE[lang_key]
        display_name = vid.split("_", 1)[1].capitalize()
        voices.append({
            "id": vid,
            "name": display_name,
            "gender": "female" if gender_key == "f" else "male",
            "language": {
                "code": meta["code"],
                "kokoro": meta["kokoro"],
                "english": meta["english"],
                "native": meta["native"],
                "country": meta["country"],
            },
            "phonemizer": meta["phonemizer"],
            "espeakVoice": meta["espeakVoice"],
            "lexicon": meta["lexicon"],
            "grade": VOICE_GRADES.get(vid, "C"),
            "sampleRate": 24000,
            "licence": APACHE_VOICE_LICENCE,
            "file": {
                "name": f"{vid}.bin",
                "url": hf_resolve(REPO, args.revision, path),
                "mirrors": mirrors,
                "sha256": sha,
                "bytes": size,
            },
        })

    doc = {
        "version": "1",
        "source": {
            "repo": REPO,
            "revision": args.revision,
            "mirrorRepo": MIRROR_REPO,
            "mirrorRevision": MIRROR_REVISION,
            "generated": generated,
            "licence": "Apache-2.0",
        },
        "models": models,
        "lexicons": LEXICONS,
        "voices": voices,
    }

    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False, indent=2)
        f.write("\n")

    sys.stderr.write(
        f"Wrote {args.out}: {len(voices)} voices, {len(models)} models (fp32/int8), "
        f"{len(LEXICONS)} lexicon packs.\n"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
