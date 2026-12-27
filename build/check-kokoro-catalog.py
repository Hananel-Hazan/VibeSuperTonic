#!/usr/bin/env python3
"""Check a generated kokoro-voices.json before it ships.

    python3 build/check-kokoro-catalog.py kokoro-voices.json

Enforces the same security, pin-integrity, and licence invariants as
build/check-piper-catalog.py plus Kokoro-specific invariants:
  * Both fp32 (model.onnx) and int8 (model_quantized.onnx) models are pinned
    with 64-hex SHA-256 hashes, positive byte sizes, and non-floating HTTPS URLs.
  * All lexicon packs (en-us, en-gb, zh, ja) have safe filenames, SHA-256 hashes,
    pinned HTTPS URLs, and stated licences.
  * Every voice id passes StorePath.IsSafeVoiceId, has no duplicates, pins a
    <id>.bin file with SHA-256, states Apache-2.0 (or explicit) licence, and
    declares sampleRate == 24000.
  * CRITICAL: Chinese (zh) and Japanese (ja) voices MUST use phonemizer "cjk-dict",
    MUST leave espeakVoice empty (""), and MUST reference their lexicon pack —
    never invoking espeak-ng and never requiring ja_dict in espeak-ng-data.
  * Espeak-backed Kokoro voices MUST only use verified espeak_SetVoiceByName
    voices in {"en-us", "en", "es", "fr", "hi", "it", "pt-br"}.
"""
import json
import re
import sys

HEX64 = re.compile(r"^[0-9a-f]{64}$")
FLOATING_REFS = ("/resolve/main/", "/resolve/master/", "/resolve/HEAD/", "/refs/heads/")
ALLOWED_ESPEAK_VOICES = {"en-us", "en", "es", "fr", "hi", "it", "pt-br"}
FORBIDDEN_ESPEAK_VOICES = {"ja", "jp", "zh", "cmn", "en-gb", "fr-fr"}
ALLOWED_PHONEMIZERS = {"espeak", "cjk-dict"}
REQUIRED_MODELS = {"fp32": "model.onnx", "int8": "model_quantized.onnx"}
REQUIRED_LEXICONS = {"en-us", "en-gb", "zh", "ja"}


def is_safe_segment(value: str) -> bool:
    return bool(value) and len(value) <= 128 and not value.startswith(".") and all(
        c.isalnum() or c in "_-." for c in value
    )


def check_url(owner: str, url: str, problems: list[str], label: str = "url") -> None:
    if not isinstance(url, str) or not url.startswith("https://"):
        problems.append(f"{owner}: {label} is not https:// ({url!r})")
        return
    for ref in FLOATING_REFS:
        if ref in url:
            problems.append(f"{owner}: {label} points at floating ref {ref!r} instead of a pinned commit")


def check_file_blob(owner: str, blob: dict, problems: list[str], expected_name: str | None = None) -> None:
    if not isinstance(blob, dict):
        problems.append(f"{owner}: file descriptor must be an object")
        return

    name = blob.get("fileName") or blob.get("name") or ""
    if not is_safe_segment(name):
        problems.append(f"{owner}: unsafe filename {name!r}")
    if expected_name is not None and name != expected_name:
        problems.append(f"{owner}: expected filename {expected_name!r}, got {name!r}")

    sha = (blob.get("sha256") or "").lower()
    if not HEX64.match(sha):
        problems.append(f"{owner}/{name}: missing or invalid 64-hex sha256")

    check_url(f"{owner}/{name}", blob.get("url") or "", problems, "url")
    for mirror in blob.get("mirrors") or []:
        check_url(f"{owner}/{name}", mirror, problems, "mirror")

    size = blob.get("bytes")
    if not isinstance(size, int) or size <= 0:
        problems.append(f"{owner}/{name}: invalid byte length {size!r}")


def main() -> int:
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    try:
        with open(path, encoding="utf-8") as f:
            doc = json.load(f)
    except Exception as e:
        sys.stderr.write(f"{path} is not readable JSON: {e}\n")
        return 1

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
        check_file_blob(f"model:{key}", m, problems, expected_name=expected_file)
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
        if not files:
            problems.append(f"lexicons[{lex_id!r}]: lists no files")
        seen_names = set()
        for fobj in files:
            check_file_blob(f"lexicon:{lex_id}", fobj, problems)
            fname = fobj.get("name") or ""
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

        check_file_blob(vid, v.get("file"), problems, expected_name=f"{vid}.bin")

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
                problems.append(f"{vid}: CJK voice ({kokoro_lang}) must use phonemizer 'cjk-dict', got {phonemizer!r}")
            if espeak_voice:
                problems.append(f"{vid}: CJK voice ({kokoro_lang}) must never set espeakVoice ({espeak_voice!r})")
            if lexicon_ref != kokoro_lang:
                problems.append(f"{vid}: CJK voice ({kokoro_lang}) must reference lexicon {kokoro_lang!r}, got {lexicon_ref!r}")
        else:
            espeak_count += 1
            if phonemizer != "espeak":
                problems.append(f"{vid}: expected phonemizer 'espeak' for {kokoro_lang!r}, got {phonemizer!r}")
            if espeak_voice in FORBIDDEN_ESPEAK_VOICES or espeak_voice not in ALLOWED_ESPEAK_VOICES:
                problems.append(
                    f"{vid}: invalid espeakVoice {espeak_voice!r} "
                    f"(expected one of {sorted(ALLOWED_ESPEAK_VOICES)})"
                )

    if problems:
        sys.stderr.write(f"{path}: {len(problems)} problem(s)\n")
        for p in problems:
            sys.stderr.write(f"  {p}\n")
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
