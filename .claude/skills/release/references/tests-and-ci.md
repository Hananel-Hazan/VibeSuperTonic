# What the tests and CI defend, and how checks are written here

Read before adding or changing a test, a check script or a CI job, and before
writing shell in `build/`.

[docs/TESTING-PLAN.md](../../../../docs/TESTING-PLAN.md), written 2026-08-27, audits the
checks against four properties — **safe, slim, fast, valid** — and is worth
reading before adding a test, because it says where a check belongs and why.

**Since 2026-08-27 CI packs and smoke-tests, and since 2026-08-30 it also
installs a real speech-dispatcher and re-runs P1's parity corpus**, which changes
how a green run should be read. Four jobs were added to
[build.yml](../../../../.github/workflows/build.yml):

- **`pack`** builds espeak-ng (cached on the pin) and runs `pack-tar.sh`, so all
  the packer's assertions (counted in [linux-packer.md](linux-packer.md)) run on every push rather than only when a human packs.
- **`smoke`** extracts that tarball into a bare `ubuntu:22.04` container — the
  oldest distro the glibc floor claims — and starts the daemon there with no
  .NET, no display, no audio device, no models and no espeak-ng installed.
  [build/smoke-test.sh](../../../../build/smoke-test.sh) is the same script you can run
  locally against any extracted release.

- **`speechd`** (S5, 2026-08-30) apt-installs `speech-dispatcher` and its
  espeak-ng module and runs
  [restore-test.sh](../../../../spike/speechd-s4-install/restore-test.sh) — 6 scenarios,
  40 checks. The question it answers is not "does our module work" but **does
  the user's screen reader still work after we install**, because trap 1 makes
  "adding one module removed every other one" the default outcome of a naive
  installer and the symptom is a blind user's desktop going quiet. No audio
  device is involved: nothing is ever played.

- **`parity`** (2026-08-30) re-runs [P1's corpus](../../../../spike/piper-phonemes/README.md)
  — 327 sentences, 8 languages — against the payload the espeak cache holds. It
  passes `--negative-control`, so five deliberate sabotages must all be caught
  *before* the parity result is believed. What it defends is not a crash: it is
  the same ids coming out slightly different, which reaches a user as a voice
  that sounds subtly wrong with nothing anywhere reporting a fault. 2.7 seconds.

**Nothing is installed into that container on purpose.** If the smoke job ever
needs `libicu`, `openssl` or `libespeak-ng` added to it, that is a finding about
the archive and belongs in `INSTALL.txt` — it is not a fix to the workflow.

Its first run found that **the daemon could not start on a fresh install**: a
routing decision read `SampleRate`, which loads the model, from the daemon's
startup path with no models present. 0.2.10 was fine; the tree packed as the
withdrawn `0.2.11` was not.

The rule the existing checks are built on, and the one to keep: **a check that
has never been observed failing is not evidence.** Every packer assertion was
sabotaged on the day it was written. Do that for the next one too.

**And one rule about the shell these checks are written in, learned the hard way
on 2026-08-30: never put an early-exiting consumer in a pipeline.** `head -c 4`,
`head -1`, `grep -q`, `awk '{... exit}'` — each of them closes the pipe while the
producer is still writing, the producer takes SIGPIPE, `set -o pipefail` hands
the assignment its 141, and `set -e` ends the script **with no message at all**.
Whether it happens is a race, so the shape passes for a dozen releases and then
fails under load: `pack-tar.sh` died twice in five runs at
`espeak-ng --stdout | head -c 4`, printing nothing, in the middle of a phonemiser
check that was working perfectly. Worse, `nm -D | grep -q` fails in the direction
that *lies* — a successful match arriving as 141 reports the export as missing.

Write it as a glob (`libs=(dir/lib*); lib="${libs[0]}"`), through a file, with
`grep -c`, or with an awk that reads to the end (`/pat/ && !seen {…; seen=1}`).
Every instance in `build/` was converted; the deterministic way to see the
failure is to make the producer write more than a 64 KB pipe buffer.
