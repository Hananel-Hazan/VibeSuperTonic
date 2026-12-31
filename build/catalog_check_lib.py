"""Shared validation helpers for VibeSuperTonic voice catalog checkers."""
from __future__ import annotations

import json
import re
import sys

HEX64 = re.compile(r"^[0-9a-f]{64}$")
HEX40 = re.compile(r"^[0-9a-f]{40}$")
FLOATING_REFS = ("/resolve/main/", "/resolve/master/", "/resolve/HEAD/", "/refs/heads/")


def is_safe_segment(value: object) -> bool:
    return (
        isinstance(value, str)
        and bool(value)
        and len(value) <= 128
        and value == value.strip()
        and not value.startswith(".")
        and all(c.isalnum() or c in "_-." for c in value)
    )


def is_safe_relpath(value: object, max_depth: int = 3) -> bool:
    if not isinstance(value, str) or not value or value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return 1 <= len(parts) <= max_depth and all(
        is_safe_segment(p) and p not in (".", "..") for p in parts
    )


def check_url(owner: str, url: object, problems: list[str], label: str = "url") -> None:
    if not isinstance(url, str) or not url.startswith("https://"):
        problems.append(f"{owner}: {label} is not https:// ({url!r})")
        return
    for ref in FLOATING_REFS:
        if ref in url:
            problems.append(
                f"{owner}: {label} points at floating ref {ref!r} instead of a pinned commit"
            )


def check_file_entry(
    owner: str,
    entry: object,
    problems: list[str],
    *,
    expected_name: str | None = None,
    expected_stem: str | None = None,
    allow_subdir: bool = False,
    allow_filename_key: bool = False,
) -> str:
    if not isinstance(entry, dict):
        problems.append(f"{owner}: file entry must be an object")
        return ""

    raw_name = (entry.get("fileName") or entry.get("name")) if allow_filename_key else entry.get("name")
    name = raw_name if isinstance(raw_name, str) else ""
    display_name = name or "(no name)"

    ok_name = is_safe_relpath(name) if allow_subdir else is_safe_segment(name)
    if not name or not ok_name:
        problems.append(f"{owner}/{display_name}: unsafe file name")

    if expected_name is not None and name != expected_name:
        problems.append(f"{owner}/{display_name}: expected file name {expected_name!r}")

    if expected_stem is not None and not name.startswith(expected_stem + "."):
        problems.append(f"{owner}/{display_name}: filename does not belong to this voice id")

    sha = entry.get("sha256")
    if not isinstance(sha, str) or not HEX64.match(sha.lower()):
        problems.append(f"{owner}/{display_name}: missing or invalid 64-hex sha256")

    check_url(f"{owner}/{display_name}", entry.get("url") or "", problems, "url")

    mirrors = entry.get("mirrors")
    if mirrors is not None:
        if not isinstance(mirrors, list):
            problems.append(f"{owner}/{display_name}: mirrors must be a list")
        else:
            for mirror in mirrors:
                check_url(f"{owner}/{display_name}", mirror, problems, "mirror")

    size = entry.get("bytes")
    if isinstance(size, bool) or not isinstance(size, int) or size <= 0:
        problems.append(f"{owner}/{display_name}: invalid byte size {size!r}")

    return name


def load_catalog_json(path: str) -> tuple[dict | None, str, int]:
    try:
        with open(path, encoding="utf-8") as f:
            raw_text = f.read()
        doc = json.loads(raw_text)
    except Exception as exc:  # noqa: BLE001
        sys.stderr.write(f"{path} is not readable JSON: {exc}\n")
        return None, "", 1

    if not isinstance(doc, dict):
        sys.stderr.write(f"{path}: root must be a JSON object\n")
        return None, raw_text, 1

    return doc, raw_text, 0


def emit_problems(path: str, problems: list[str], limit: int | None = 40) -> int:
    if not problems:
        return 0
    sys.stderr.write(f"{path}: {len(problems)} problem(s)\n")
    shown = problems if limit is None else problems[:limit]
    for problem in shown:
        sys.stderr.write(f"  {problem}\n")
    if limit is not None and len(problems) > limit:
        sys.stderr.write(f"  ... and {len(problems) - limit} more\n")
    return 1
