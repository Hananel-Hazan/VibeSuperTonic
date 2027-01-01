# Version history

What each version was, and why some numbers were skipped or reused. Moved here
from `CLAUDE.md` on 2026-12-24. The rules for choosing the next number are in
[the release skill](../.claude/skills/release/SKILL.md). After a release, record here what
shipped, its tag and commit, and the snap revision. The versions with no row here
(0.2.14 to 0.2.16 among them) are covered by their tags or by
[RELEASE_NOTES.md](../RELEASE_NOTES.md).

**Where it stands.** `0.4.0` shipped as `v0.4.0` (`0406de3`) on 2027-01-01 (chosen by the user on 2026-12-26 for the full multi-engine release in [docs/MULTI-ENGINE-PLAN.md](MULTI-ENGINE-PLAN.md), Stages 0A–5, plus revamp Phases 0–5 and GitHub issues #7 and #8). `Dev` and `main` are unified at `v0.4.0`. All 8 `build.yml` jobs (stable-grade tag run `53183310870` and `Dev` run `53180638402`), `release.yml` (run `53180638020`), and `flathub.yml` (run `53180643228`) passed, alongside 3,405 Linux tests and a full Windows 10 VM sweep (`141/141` `Launcher.Tests`, live 5-engine x64/x86 SAPI speech, and live `winget validate` + `winget install --manifest` on the `1.28.0` manifests). GitHub Release `v0.4.0` carries all 5 assets (`win.zip`, `linux-x64.tar.gz`, `x86_64.AppImage`, `x86_64.flatpak`, and stable-grade `amd64.snap`); Snap Store `edge` has stable-grade revision 24 awaiting human promotion; `microsoft/winget-pkgs#510887` is updated to `0.4.0` on schema `1.28.0`. **Everything after `0.4.0` is a decision to ask about**: propose a bump from what changed, and ask the user.

**The three-release sequence settled on 2026-08-24 is spent.** `<VstVersion>` became
`0.3.0`, **shipped 2026-11-30** (work began 2026-11-09); it was chosen by the user as one release
covering the six batches of [docs/FIX-PLAN-2026-11-09.md](FIX-PLAN-2026-11-09.md).
The 0.2.12 to 0.2.16 artifacts were deleted from `dist/` on 2026-11-09. (This paragraph
has gone stale before; the table below does not list every version.) `0.2.11` shipped on
2026-08-30 and is tagged `v0.2.11`; the bump followed the same day, which is the
rule in the release skill (bump when a version's work begins) working rather than a coincidence.

| Version | What it is | State |
| --- | --- | --- |
| `0.2.8` | The Linux tarball. Inherited the number Windows had already shipped — the shared-version rule working, not an accident | packed |
| `0.2.9` | The AppImage, beside the tarball — [Phase 9](LINUX-PORT-PLAN.md#phase-9) | **shipped 2026-08-24** |
| `0.2.10` | A portable home that made the hotkeys unbindable, and a remedy for it that could orphan the store | **shipped 2026-08-25**, and at the time the newest release that actually worked |
| `0.2.11` | The GPU fix, the fresh-install fix, all of P5, all of Piper P0–P5, a Speech Dispatcher module — [SPEECHD-PLAN.md](SPEECHD-PLAN.md) — and the moved-install startup check | **shipped 2026-08-30**, tagged `v0.2.11` |
| ~~`0.2.12`~~ | ~~Skipped~~ | superseded: the number was used after all, on 2026-08-30, in the second `0.2.12` row below |
| `0.2.13` | Two numbers that did not describe the daemon: a benchmark measuring a `TotalStep` no voice ran at, and a banner that could not clear its own warning. Both reported from the running install | **packed and installed on the user's machine 2026-08-30, tagged `v0.2.13`, not published.** (It briefly carried this project's work on 2026-08-28 before being reclaimed to `0.2.11`; nothing was ever cut under it then) |
| `0.2.12` | All ten of TESTING-PLAN's items, the ORT hash pin, and four window fixes — the Tune tab's unreadable dropdowns, the Pronunciations tab losing unsaved rules, the scope label, and a false claim in `INSTALL.txt` | **packed and installed on the user's machine 2026-08-30, tagged `v0.2.12`, not published.** It began as "checks only, accumulates until it carries something visible" — and then it did |
| `0.2.17` | The snap and the Flatpak — [STORE-SUBMISSION.md](STORE-SUBMISSION.md) — and the sandbox-aware store, install check and socket they need. Chosen by the user as a patch release | **shipped 2026-10-16**, tagged `v0.2.17` (`ccc2da9`), on GitHub Releases with the Windows ZIP; snap revision 16 (stable grade) on `edge` |
| `0.2.18` | The fixes the first desktop test of the store packages found: the snap's tray-window export, the Flatpak's window on Wayland and its tray icon. Chosen by the user as a patch release | **shipped 2026-10-16**, tagged `v0.2.18` (`1e85f40`), on GitHub Releases; snap revision 18 (stable grade) on `edge` |
| `0.2.19` | The read key stops a reading of the same selection; for programs that publish no highlight, the clipboard switch's Wayland ordering and opt-in AutoCopy (Ctrl+C through the RemoteDesktop portal); the AppImage binding fix. Chosen by the user as a patch release | **shipped 2026-11-08**, tagged `v0.2.19` (`d4e090b`), on GitHub Releases with the Windows ZIP, snap and Flatpak; snap revision 21 (stable grade) on `stable` |
| `0.3` | ~~Piper as a second engine~~ — P0–P5 **shipped inside 0.2.11**, so this number is now free for whatever the next feature release turns out to be | superseded: `0.3.0` below is the next release, chosen 2026-11-09 |
| `0.3.0` | One release covering the six batches of [docs/FIX-PLAN-2026-11-09.md](FIX-PLAN-2026-11-09.md) (the code review's 103 items), item 84's second-chunk cut and edge trimming, and a 1.05 default speed ceiling. Chosen by the user | **shipped 2026-11-30**, tagged `v0.3.0` (`3ce1201`), on GitHub Releases with the tarball, AppImage, Flatpak, Windows ZIP and snap; snap revision 23 (stable grade) on `edge`, not yet promoted |
| `0.3.1` | Batch 1 of [docs/CODE-REVIEW-2026-11-30.md](CODE-REVIEW-2026-11-30.md) (Tracks 1A–1D: Linux safety, 0.3.0 regressions, `VibeSuperTonic.Ui.Tests`, packaging, CI, zero Linux warnings & docs) plus pre-push hotfixes (`#154`, `#155`, `#158`, `#162` CI TRX). Chosen by the user | **packed and tagged 2026-12-01**, `v0.3.1` (`4fcb631`), tag not yet pushed; snap, Flatpak and Windows ZIP from CI |
| `0.3.2` | Batches 0 to 5 of [docs/0.4.0-PLAN.md](0.4.0-PLAN.md) (Schema v9 foundation, remaining Linux review & bug-hunt fixes, Windows catch-up, multilingual routing, pitch & silence parity, MPRIS2, in-app shortcuts, and `SpeechTextCleaner`). Chosen by the user as `0.3.2` (2026-12-04) | **shipped 2026-12-18**, tagged `v0.3.2` (`f69e40d`), on GitHub Releases (Latest) with the tarball, AppImage and Windows ZIP, uploaded by hand with `release.yml` disabled for the tag push so CI could not attach an untested ZIP; no snap or Flatpak yet. Windows ZIP built and fully verified on a Windows 10 LTSC VM from `c594c84` (same code), SHA-256 in `build/winget/`; Linux tarball and AppImage packed locally |
| `0.4.0` | Full multi-engine expansion ([docs/MULTI-ENGINE-PLAN.md](MULTI-ENGINE-PLAN.md), Stages 0A–5): Phonikud Hebrew, Kokoro 82M (timestamped), Phonon 31M (streaming), BlueTTS V3 (multilingual + inline HE/EN + voice cloning + `polyg2p`), Windows SAPI 5 multi-engine convergence, revamp Phases 0–5 (update checker, non-frozen measurement queue, layout/Supertonic-absent guardrails), and issues #7 (regex pronunciation rules) and #8 (Cinnamon shortcut setup + copyable command fix). Chosen by the user on 2026-12-26 | **shipped 2027-01-01**, tagged `v0.4.0` (`0406de3`), on GitHub Releases with the Windows ZIP, Linux tarball, AppImage, Flatpak, and stable-grade snap; snap revision 24 (stable grade) on `edge`, awaiting human promotion; `microsoft/winget-pkgs#510887` updated to `0.4.0` (schema `1.28.0`) |

**A first `0.2.11` was packed and then withdrawn the same day**, and the
reasoning on both sides is worth keeping. (The number was later reclaimed by the
current work — see below. Everything in this paragraph is about the *withdrawn*
artifact, which no longer exists anywhere.) It was cut from `7ed7a67` on purpose: the GPU fix
landed after 0.2.10's artifacts were packed, and by then P5 had put espeak-ng in
the archive and moved the whole thing to GPL-3.0-or-later — which is not
something a user should discover in a patch release. Then
[the new smoke test](../build/smoke-test.sh) found that **the daemon could not start
on a fresh install** in that same tree, and the fix for it lives in a tree that
also contains P5. Re-cutting a no-espeak patch release meant a second branch and
a second pack run to ship something that had already been overtaken. Nothing was
published, so it was deleted instead — which is exactly what left the number free
to take again.

**So `0.2.11` carries all of it**: the GPU fallback, the fresh-install fix, P5's
phonemiser, and the Speech Dispatcher module. It is the release where
GPL-3.0-or-later first applies — say so in its notes. Everything up to and
including the shipped `0.2.10` contains no espeak-ng.

**The number went back to `0.2.11` on 2026-08-28, and it was free to take.**
This work carried `0.2.13` for a day. Nothing was ever published as `0.2.11`,
`0.2.12` or `0.2.13` — the withdrawn `0.2.11` was deleted rather than released —
so no artifact anywhere claims those numbers and reusing the first of them
collides with nothing. What it does mean: **`dist/` may still hold a
`0.2.13` tarball from before the renumber, and it is not a release.** Delete it
rather than reasoning about it.

**`0.2.10` shipped under the older rule**, when `<VstVersion>` still named the version
just shipped, with the bump committed alongside the work. That is the same thing as
today's rule (bump when the work begins) by accident.
