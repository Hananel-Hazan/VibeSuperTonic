#!/usr/bin/env python3
"""Unit and sabotage tests for build/catalog_check_lib.py and the four catalog checkers."""
from __future__ import annotations

import copy
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True

BUILD_DIR = Path(__file__).resolve().parent
REPO_ROOT = BUILD_DIR.parent
if str(BUILD_DIR) not in sys.path:
    sys.path.insert(0, str(BUILD_DIR))

import catalog_check_lib as lib  # noqa: E402


def test_library_units() -> None:
    assert lib.is_safe_segment("af_heart")
    assert lib.is_safe_segment("pt_PT-tugão-medium")
    assert not lib.is_safe_segment("")
    assert not lib.is_safe_segment(".hidden")
    assert not lib.is_safe_segment("../escape")
    assert not lib.is_safe_segment("a/b")
    assert not lib.is_safe_segment("x" * 129)

    assert lib.is_safe_relpath("polyg2p_data/en.lex")
    assert lib.is_safe_relpath("a/b/c.bin")
    assert not lib.is_safe_relpath("/abs/path")
    assert not lib.is_safe_relpath("a\\b")
    assert not lib.is_safe_relpath("a/../b")
    assert not lib.is_safe_relpath("a/b/c/d")

    probs: list[str] = []
    lib.check_url("owner", "http://example.com/a", probs)
    lib.check_url("owner", "https://huggingface.co/x/y/resolve/main/z", probs)
    lib.check_url("owner", "https://huggingface.co/x/y/resolve/refs/heads/main/z", probs)
    assert len(probs) == 3, probs

    probs = []
    lib.check_file_entry(
        "owner",
        {
            "name": "good.onnx",
            "sha256": "a" * 64,
            "url": "https://huggingface.co/org/repo/resolve/0123456789abcdef0123456789abcdef01234567/good.onnx",
            "bytes": 123,
        },
        probs,
        expected_name="good.onnx",
    )
    assert not probs, probs

    probs = []
    lib.check_file_entry(
        "owner",
        {
            "name": "bad.onnx",
            "sha256": "short",
            "url": "https://huggingface.co/org/repo/resolve/main/bad.onnx",
            "bytes": True,
        },
        probs,
        expected_name="good.onnx",
    )
    assert len(probs) == 4, probs


def run_checker(script: str, json_path: Path) -> subprocess.CompletedProcess[str]:
    env = os.environ.copy()
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    return subprocess.run(
        [sys.executable, "-B", str(BUILD_DIR / script), str(json_path)],
        capture_output=True,
        text=True,
        env=env,
        check=False,
    )


def assert_sabotage(script: str, base_doc: dict, mutator, expected_substr: str, label: str) -> None:
    doc = copy.deepcopy(base_doc)
    mutator(doc)
    with tempfile.TemporaryDirectory(prefix="vst-cat-test-") as tmp:
        p = Path(tmp) / "catalog.json"
        p.write_text(json.dumps(doc), encoding="utf-8")
        res = run_checker(script, p)
        assert res.returncode != 0, f"{script} unexpectedly passed for sabotage: {label}"
        combined = res.stdout + res.stderr
        assert expected_substr in combined, (
            f"{script} sabotage {label!r} missing {expected_substr!r}; got:\n{combined}"
        )


def test_real_catalogs_and_sabotages() -> None:
    catalogs = {
        "piper-voices.json": "check-piper-catalog.py",
        "kokoro-voices.json": "check-kokoro-catalog.py",
        "phonon-voices.json": "check-phonon-catalog.py",
        "bluetts-voices.json": "check-bluetts-catalog.py",
    }

    loaded: dict[str, dict] = {}
    for fname, script in catalogs.items():
        path = REPO_ROOT / fname
        res = run_checker(script, path)
        assert res.returncode == 0, f"{script} failed on {fname}:\n{res.stdout}\n{res.stderr}"
        loaded[fname] = json.loads(path.read_text(encoding="utf-8"))

    # Piper sabotages
    piper = loaded["piper-voices.json"]
    assert_sabotage(
        "check-piper-catalog.py",
        piper,
        lambda d: d["voices"][0]["files"][0].update({"sha256": ""}),
        "64-hex sha256",
        "piper missing sha256",
    )
    assert_sabotage(
        "check-piper-catalog.py",
        piper,
        lambda d: d["voices"][0]["files"][0].update({"url": "https://huggingface.co/x/y/resolve/main/z.onnx"}),
        "floating ref",
        "piper floating ref",
    )
    assert_sabotage(
        "check-piper-catalog.py",
        piper,
        lambda d: d["voices"][0].update({"id": "../evil"}),
        "not a voice id",
        "piper unsafe id",
    )
    assert_sabotage(
        "check-piper-catalog.py",
        piper,
        lambda d: d["voices"][0]["licence"].update({"name": ""}),
        "states no licence",
        "piper empty licence",
    )

    # Kokoro sabotages
    kokoro = loaded["kokoro-voices.json"]
    assert_sabotage(
        "check-kokoro-catalog.py",
        kokoro,
        lambda d: d["models"]["int8"].update({"url": "https://huggingface.co/x/y/refs/heads/main/m.onnx"}),
        "floating ref",
        "kokoro floating ref",
    )
    def sabotage_kokoro_cjk(d: dict) -> None:
        for v in d["voices"]:
            if (v.get("language") or {}).get("kokoro") in ("zh", "ja"):
                v["espeakVoice"] = "ja"
                return
        raise AssertionError("no CJK voice found in kokoro catalog")
    assert_sabotage(
        "check-kokoro-catalog.py",
        kokoro,
        sabotage_kokoro_cjk,
        "must never set espeakVoice",
        "kokoro CJK espeakVoice",
    )
    assert_sabotage(
        "check-kokoro-catalog.py",
        kokoro,
        lambda d: d["lexicons"].pop("ja"),
        "missing required lexicon pack 'ja'",
        "kokoro missing lexicon",
    )

    # Phonon sabotages
    phonon = loaded["phonon-voices.json"]
    assert_sabotage(
        "check-phonon-catalog.py",
        phonon,
        lambda d: d["source"].update({"revision": "main"}),
        "40-char commit SHA",
        "phonon non-sha revision",
    )
    def sabotage_phonon_order(d: dict) -> None:
        files = d["sharedDependencies"]["phonon-int8"]["files"]
        for i, f in enumerate(files):
            if f["name"] == "model_int8.onnx":
                onnx_idx = i
            elif f["name"] == "model_int8.onnx_data":
                data_idx = i
        files[onnx_idx], files[data_idx] = files[data_idx], files[onnx_idx]
    assert_sabotage(
        "check-phonon-catalog.py",
        phonon,
        sabotage_phonon_order,
        "must appear BEFORE",
        "phonon external data order",
    )

    # BlueTTS sabotages
    bluetts = loaded["bluetts-voices.json"]
    assert_sabotage(
        "check-bluetts-catalog.py",
        bluetts,
        lambda d: d["sharedDependencies"]["bluetts-int8"]["files"].append({
            "name": "de.lex",
            "url": "https://huggingface.co/notmax123/BlueV3-onnx/resolve/" + "a" * 40 + "/de.lex",
            "sha256": "b" * 64,
            "bytes": 100,
        }),
        "forbidden CC-BY-SA file",
        "bluetts de.lex",
    )
    assert_sabotage(
        "check-bluetts-catalog.py",
        bluetts,
        lambda d: d["sharedDependencies"]["bluetts-int8"]["licence"].update({"name": "CC-BY-SA-4.0"}),
        "CC-BY-SA",
        "bluetts cc-by-sa text",
    )
    assert_sabotage(
        "check-bluetts-catalog.py",
        bluetts,
        lambda d: d["sharedDependencies"]["bluetts-int8"]["files"][0].update({
            "url": "https://huggingface.co/notmax123/BlueV3-onnx/resolve/" + "a" * 40 + "/polyg2p_data/en.lex"
        }),
        "polyg2p_data_nolex/",
        "bluetts polyg2p_data url",
    )


def main() -> int:
    test_library_units()
    test_real_catalogs_and_sabotages()
    print("ok: catalog_check_lib and all 4 catalog checkers passed unit + sabotage suites")
    return 0


if __name__ == "__main__":
    sys.exit(main())
