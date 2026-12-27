#!/usr/bin/env python3
"""Check a generated piper-voices.json before it ships.

    python3 build/check-piper-catalog.py piper-voices.json

Called by build/pack-tar.sh as assertion 3b, and runnable by hand. A separate
file rather than a heredoc inside the packer because the packer is bash and this
is the third language in it; a script can also be run on its own when the
catalog is regenerated, which is exactly when these need checking.

WHAT IT IS FOR. Every failure here produces a catalog that parses perfectly, the
Voices tab renders happily, and the product is wrong:

  * A voice with no sha256 downloads UNVERIFIED. ModelDownloader treats an empty
    hash as "nothing to check" — deliberately, for the Supertonic manifest's
    small JSON blobs — so this is the one field whose absence is silent all the
    way to a corrupt model on a user's disk.
  * A voice with no https url cannot download at all, and the failure arrives
    after the user has accepted a licence and clicked Download.
  * A voice with no licence text puts an empty gate in front of a person. The
    gate is the whole of trap 7's answer, and an empty one is worse than none
    because it looks like consent was obtained.
  * A duplicate id means two catalog rows share one directory, and whichever was
    installed second wins with the first one's name still on screen.
  * AN ID THAT IS A PATH is the one entry here that is a security problem rather
    than a defect. The id names a directory under the store, and removing a voice
    hands that directory to a recursive delete. Core refuses these at runtime
    (StorePath.IsSafeVoiceId), and this is the same rule applied at pack time so
    a generator change cannot ship one.
  * A voice naming no espeakVoice cannot be phonemised, and nothing downstream
    can tell which dictionary it needs. The packer runs every one of these
    against the espeak data it is about to ship — a missing dictionary makes
    espeak-ng exit 0 and return no phonemes — so an entry without one silently
    removes a voice from that check rather than failing it.

The size ceiling is in the packer rather than here, because it is a fact about
the archive rather than about the catalog.
"""
import json
import re
import sys

HEX64 = re.compile(r"^[0-9a-f]{64}$")
SUPPORTED_PHONEME_TYPES = {"espeak", "phonikud"}
FLOATING_REFS = ("/resolve/main/", "/resolve/master/", "/resolve/HEAD/")
PHONIKUD_REQUIRED_FILES = {"phonikud-1.0.int8.onnx", "tokenizer.json"}


def is_safe_segment(value):
    return bool(value) and not value.startswith(".") and all(c.isalnum() or c in "_-." for c in value)


def check_file_entry(owner, f, problems, expected_stem=None):
    name = f.get("name") or "(no name)"

    if name == "(no name)" or not is_safe_segment(name):
        problems.append(f"{owner}/{name}: unsafe file name")

    if not HEX64.match((f.get("sha256") or "").lower()):
        problems.append(f"{owner}/{name}: no sha256 — it would download unverified")

    url = f.get("url") or ""
    if not url.startswith("https://"):
        problems.append(f"{owner}/{name}: no https url")
    for ref in FLOATING_REFS:
        if ref in url:
            problems.append(f"{owner}/{name}: url points at floating {ref} instead of a pinned revision")

    for mirror in f.get("mirrors") or []:
        if not isinstance(mirror, str) or not mirror.startswith("https://"):
            problems.append(f"{owner}/{name}: non-https mirror url {mirror!r}")
        else:
            for ref in FLOATING_REFS:
                if ref in mirror:
                    problems.append(f"{owner}/{name}: mirror url points at floating {ref} instead of a pinned revision")

    if not isinstance(f.get("bytes"), int) or f["bytes"] <= 0:
        problems.append(f"{owner}/{name}: no size")

    if expected_stem is not None and not name.startswith(expected_stem + "."):
        problems.append(f"{owner}/{name}: filename does not belong to this voice id")


def main():
    if len(sys.argv) != 2:
        sys.stderr.write(__doc__)
        return 2

    path = sys.argv[1]
    try:
        with open(path, encoding="utf-8") as f:
            doc = json.load(f)
    except Exception as e:                                       # noqa: BLE001
        sys.stderr.write(f"{path} is not readable JSON: {e}\n")
        return 1

    voices = doc.get("voices") or []
    shared_deps = doc.get("sharedDependencies") or {}
    problems = []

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
                f"sharedDependencies[{dep_id!r}]: folder {folder!r} is not a safe directory name")
        dep_licence = dep.get("licence") or {}
        if not (dep_licence.get("name") or "").strip():
            problems.append(f"sharedDependencies[{dep_id!r}]: states no licence")
        dep_files = dep.get("files") or []
        if not dep_files:
            problems.append(f"sharedDependencies[{dep_id!r}]: lists no files")
        dep_file_names = set()
        for f in dep_files:
            check_file_entry(f"shared:{dep_id}", f, problems)
            fname = f.get("name") or ""
            if fname in dep_file_names:
                problems.append(f"sharedDependencies[{dep_id!r}]: duplicate file {fname!r}")
            dep_file_names.add(fname)
        if dep_id.lower() == "phonikud":
            if folder != "phonikud":
                problems.append(
                    f"sharedDependencies[{dep_id!r}]: folder must be 'phonikud' (got {folder!r}) "
                    "to match PhonikudAssets.FolderName")
            missing = sorted(PHONIKUD_REQUIRED_FILES - dep_file_names)
            if missing:
                problems.append(
                    f"sharedDependencies[{dep_id!r}]: missing required Phonikud file(s): {', '.join(missing)}")

    if not voices:
        problems.append("the catalog lists no voices")

    seen = {}
    phonikud_count = 0
    for v in voices:
        vid = v.get("id") or "(no id)"

        # Same rule as StorePath.IsSafeVoiceId, and it must stay the same rule:
        # letters (Unicode — pt_PT-tugão-medium is real), digits, and the three
        # separators upstream uses. No path separator, no leading dot.
        if vid != "(no id)" and not is_safe_segment(vid):
            problems.append(
                f"{vid!r}: is not a voice id — it names a directory under the store, "
                "and `voice remove` deletes that directory recursively")

        if vid in seen:
            problems.append(f"{vid}: appears twice; two rows would share one directory")
        seen[vid] = True

        files = v.get("files") or []
        if len(files) != 2:
            problems.append(f"{vid}: has {len(files)} files, expected the .onnx and its .onnx.json")

        for f in files:
            check_file_entry(vid, f, problems, expected_stem=vid)

        licence = v.get("licence") or {}
        if not (licence.get("name") or "").strip():
            problems.append(f"{vid}: states no licence, and the download gate has nothing to show")

        phoneme_type = str(v.get("phonemeType", "espeak")).strip().lower()
        if phoneme_type not in SUPPORTED_PHONEME_TYPES:
            problems.append(
                f"{vid}: unsupported phonemeType {phoneme_type!r} "
                f"(expected one of {sorted(SUPPORTED_PHONEME_TYPES)})")

        espeak_voice = (v.get("espeakVoice") or "").strip()
        dep_refs = v.get("sharedDependencies") or []
        if not isinstance(dep_refs, list):
            problems.append(f"{vid}: sharedDependencies must be a list")
            dep_refs = []
        for dep_id in dep_refs:
            if dep_id not in shared_deps:
                problems.append(f"{vid}: references unknown sharedDependency {dep_id!r}")

        if phoneme_type == "espeak":
            # Not derived from the language code, and it must not be: no_NO's voice
            # is "nb", es_MX's is "es-419". The generator takes it from the model's
            # own config, which is the only authority on what it was trained against.
            if not espeak_voice:
                problems.append(f"{vid}: names no espeakVoice, so nothing can check it phonemises")
        elif phoneme_type == "phonikud":
            phonikud_count += 1
            if espeak_voice:
                problems.append(
                    f"{vid}: phonikud voice must not set espeakVoice ({espeak_voice!r}); "
                    "Phonikud voices must never invoke espeak-ng")
            if "phonikud" not in dep_refs:
                problems.append(
                    f"{vid}: phonikud voice must declare 'phonikud' in sharedDependencies")

        speakers = v.get("speakers")
        names = v.get("speakerNames") or []
        if isinstance(speakers, int) and speakers > 1 and len(names) != speakers:
            problems.append(
                f"{vid}: claims {speakers} speakers but names {len(names)}; "
                "the picker indexes that list by sid")

    if problems:
        sys.stderr.write(f"{path}: {len(problems)} problem(s)\n")
        for p in problems:
            sys.stderr.write(f"  {p}\n")
        return 1

    source = doc.get("source") or {}
    extra = f" ({phonikud_count} phonikud, {len(shared_deps)} shared dep(s))" if phonikud_count or shared_deps else ""
    print(f"catalog: {len(voices)} voices{extra} pinned to "
          f"{source.get('repo', '?')}@{source.get('revision', '?')}, "
          "all hashed, all stating a licence")
    return 0


if __name__ == "__main__":
    sys.exit(main())
