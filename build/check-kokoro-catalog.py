#!/usr/bin/env python3
"""Check a generated kokoro-voices.json before it ships.

    python3 build/check-kokoro-catalog.py kokoro-voices.json

Enforces the shared catalog invariants plus Kokoro-specific invariants:
  * Both fp32 (model.onnx) and int8 (model_quantized.onnx) models are pinned.
  * All lexicon packs (en-us, en-gb, zh, ja) are pinned and licensed.
  * Every voice id passes StorePath.IsSafeVoiceId, pins <id>.bin, states a
    licence, and declares sampleRate == 24000.
  * Chinese (zh) and Japanese (ja) voices MUST use phonemizer "cjk-dict",
    leave espeakVoice empty, and reference their lexicon pack.
  * Espeak-backed Kokoro voices MUST only use verified espeak voices.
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

ALLOWED_ESPEAK_VOICES = {"en-us", "en", "es", "fr", "hi", "it", "pt-br"}
FORBIDDEN_ESPEAK_VOICES = {"ja", "jp", "zh", "cmn", "en-gb", "fr-fr"}
ALLOWED_PHONEMIZERS = {"espeak", "cjk-dict"}
REQUIRED_MODELS = {"fp32": "model.onnx", "int8": "model_quantized.onnx"}
REQUIRED_LEXICONS = {"en-us", "en-gb", "zh", "ja"}


def main() -> int:
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    doc, _, rc = load_catalog_json(path)
    if doc is None:
        return rc

    problems: list[str] = []

    models = doc.get("models")
    if not isinstance(models, dict):
        problems.append("models must be a JSON object")
        models = {}

    for key, expected_file in REQUIRED_MODELS.items():
        m = models.get(key)
        if not isinstance(m, dict):
            problems.append(f"models[{key!r}]: missing required model precision entry")
            continue
        check_file_entry(
            f"model:{key}", m, problems, expected_name=expected_file, allow_filename_key=True
        )
        lic = m.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"model:{key}: states no licence")

    lexicons = doc.get("lexicons")
    if not isinstance(lexicons, dict):
        problems.append("lexicons must be a JSON object")
        lexicons = {}

    for req_lex in sorted(REQUIRED_LEXICONS):
        if req_lex not in lexicons:
            problems.append(f"lexicons: missing required lexicon pack {req_lex!r}")

    for lex_id, lex in lexicons.items():
        if not isinstance(lex, dict):
            problems.append(f"lexicons[{lex_id!r}]: must be an object")
            continue
        lic = lex.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"lexicons[{lex_id!r}]: states no licence")
        files = lex.get("files") or []
        if not isinstance(files, list) or not files:
            problems.append(f"lexicons[{lex_id!r}]: lists no files")
            files = []
        seen_names: set[str] = set()
        for fobj in files:
            fname = check_file_entry(
                f"lexicon:{lex_id}", fobj, problems, allow_filename_key=True
            )
            if fname in seen_names:
                problems.append(f"lexicons[{lex_id!r}]: duplicate filename {fname!r}")
            seen_names.add(fname)

    voices = doc.get("voices")
    if not isinstance(voices, list) or not voices:
        problems.append("voices must be a non-empty JSON array")
        voices = []

    seen_ids: set[str] = set()
    cjk_count = 0
    espeak_count = 0

    for v in voices:
        if not isinstance(v, dict):
            problems.append("voice entry must be an object")
            continue

        vid = v.get("id") or ""
        if not is_safe_segment(vid):
            problems.append(f"{vid!r}: unsafe voice id")
        if vid.lower() in seen_ids:
            problems.append(f"{vid}: duplicate voice id")
        seen_ids.add(vid.lower())

        if v.get("sampleRate") != 24000:
            problems.append(f"{vid}: expected sampleRate 24000, got {v.get('sampleRate')!r}")

        lic = v.get("licence") or {}
        if not (lic.get("name") or "").strip():
            problems.append(f"{vid}: states no licence")

        check_file_entry(
            vid, v.get("file"), problems, expected_name=f"{vid}.bin", allow_filename_key=True
        )

        lang_obj = v.get("language") or {}
        kokoro_lang = (lang_obj.get("kokoro") or "").strip().lower()
        phonemizer = (v.get("phonemizer") or "").strip().lower()
        espeak_voice = (v.get("espeakVoice") or "").strip().lower()
        lexicon_ref = (v.get("lexicon") or "").strip().lower()

        if phonemizer not in ALLOWED_PHONEMIZERS:
            problems.append(f"{vid}: unsupported phonemizer {phonemizer!r}")

        if lexicon_ref and lexicon_ref not in lexicons:
            problems.append(f"{vid}: references unknown lexicon pack {lexicon_ref!r}")

        if kokoro_lang in ("zh", "ja"):
            cjk_count += 1
            if phonemizer != "cjk-dict":
                problems.append(
                    f"{vid}: CJK voice ({kokoro_lang}) must use phonemizer 'cjk-dict', got {phonemizer!r}"
                )
            if espeak_voice:
                problems.append(
                    f"{vid}: CJK voice ({kokoro_lang}) must never set espeakVoice ({espeak_voice!r})"
                )
            if lexicon_ref != kokoro_lang:
                problems.append(
                    f"{vid}: CJK voice ({kokoro_lang}) must reference lexicon {kokoro_lang!r}, got {lexicon_ref!r}"
                )
        else:
            espeak_count += 1
            if phonemizer != "espeak":
                problems.append(
                    f"{vid}: expected phonemizer 'espeak' for {kokoro_lang!r}, got {phonemizer!r}"
                )
            if espeak_voice in FORBIDDEN_ESPEAK_VOICES or espeak_voice not in ALLOWED_ESPEAK_VOICES:
                problems.append(
                    f"{vid}: invalid espeakVoice {espeak_voice!r} "
                    f"(expected one of {sorted(ALLOWED_ESPEAK_VOICES)})"
                )

    if emit_problems(path, problems, limit=None):
        return 1

    src = doc.get("source") or {}
    print(
        f"kokoro catalog: {len(voices)} voices ({espeak_count} espeak, {cjk_count} cjk-dict), "
        f"{len(models)} models (fp32/int8), {len(lexicons)} lexicons pinned to "
        f"{src.get('repo', '?')}@{src.get('revision', '?')[:12]}, all hashed"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
