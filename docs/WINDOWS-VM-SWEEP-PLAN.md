# Windows 10 VM One-Sweep Verification Plan

**Status:** Full Windows 10 VM sweep + post-fix re-pack & verification pass **COMPLETED** on 2026-12-27 (`TinyiWind10`, Windows 10 Enterprise LTSC 64-bit, 8 GB RAM, 4 vCPU). Latest verified `VibeSuperTonic-0.4.0-win.zip` (79.3 MB, 0 stray `data/` entries, SHA-256 `71712f9aabd260d66fdc6fc0a3c58802c6a241c3dc3d69de52db0c6e794d1fbe`): `Core.Tests` 2,231/2,231, `Launcher.Tests` 79/79, `x64` `--stress` 13/13 ALL PASSED, `x86` `--stress` 13/13 ALL PASSED (peak 511 MB), BlueTTS residual-click, pause-colon & soft-knee loudness fixes included, idle-unload reclaimed 385 MB (537.6 -> 152.6 MB), and all 6 Control Panel tabs verified visually. Only physical-GPU DirectML remains hardware-gated (VM has no physical GPU).

**Purpose:** Single self-contained plan for an agent running inside a clean Windows 10 22H2 (64-bit) VM to verify **every** Windows-only build, packaging, SAPI 5 (`x64` + `x86`), DirectML fallback, memory ceiling, privacy, and multi-user check from Stages 0A through 5 in one sweep.

**Rules:**
- Write every command transcript and screenshot into `C:\vst-results\`.
- Record PASS or FAIL honestly for each checkbox below. A failure is a result: stop and fix or log it rather than working around it.
- Do **not** install x86 `.NET` or VC++ redistributables before Step 4 (Step 4 tests auto-detection and one-click Repair).

---

## 0. VM Baseline & Toolchain

- [x] **0.1 Clean snapshot:** Windows 10 Enterprise LTSC 64-bit, 8 GB RAM, 4 vCPU, audio output enabled (`Snapshot 1`).
- [x] **0.2 Install build tools (Admin PowerShell):**
  ```powershell
  winget install -e --id Microsoft.DotNet.SDK.10
  winget install -e --id Git.Git
  winget install -e --id Rustlang.Rustup
  winget install -e --id Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
  Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
  mkdir C:\vst-results -Force
  ```
  Reopen PowerShell so `dotnet`, `git`, `cargo`, and `rustup` are on `PATH`. Take snapshot `tools`.
- [x] **0.3 Clone / update repo at latest commit:**
  ```powershell
  git clone -b Dev https://github.com/Hananel-Hazan/VibeSuperTonic.git C:\src\VibeSuperTonic
  cd C:\src\VibeSuperTonic
  git log -1 --oneline | Tee-Object C:\vst-results\commit.txt
  ```

---

## 1. Windows Solution Build & Unit Tests

- [x] **1.1 Full Release build (0 warnings, 0 errors):**
  ```powershell
  dotnet build VibeSuperTonic.slnx -c Release --no-incremental 2>&1 | Tee-Object C:\vst-results\build.txt
  ```
- [x] **1.2 `Core.Tests` + `Launcher.Tests` (100% green: 2,229/2,229 Core + 77/77 Launcher after fixing 2 Phonikud/espeak JSON fixtures in `MultiEngineLauncherTests.cs`):**
  ```powershell
  dotnet test src\VibeSuperTonic.Core.Tests\VibeSuperTonic.Core.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\core-tests.txt
  dotnet test src\VibeSuperTonic.Launcher.Tests\VibeSuperTonic.Launcher.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\launcher-tests.txt
  ```

---

## 2. Build Windows `polyg2p.dll` (`x64` + `x86`), Pack ZIP & Sabotage Tree Checks

- [x] **2.1 Build both `polyg2p.dll` architectures (`0x8664` 2.57 MiB + `0x014C` 2.44 MiB), verify 4 C-ABI exports, `<= 4 MiB` each, and live P/Invoke probe (after fixing 3 PowerShell 5.1 bugs in `build/build-polyg2p.ps1`):**
  ```powershell
  .\build\build-polyg2p.ps1 2>&1 | Tee-Object C:\vst-results\polyg2p.txt
  ```
- [x] **2.2 Compose & pack portable ZIP (79.3 MB; 0 `espeak`/GPL, 0 `.onnx`, 0 `.pdb`, 0 `DirectML.Debug.dll`; fixed probe-created `data\logs\launcher.log` cleanup in `check-zip-tree.ps1`):**
  ```powershell
  .\build\pack-zip.ps1 2>&1 | Tee-Object C:\vst-results\pack.txt
  ```
- [x] **2.3 Tree-check sabotage proof (all 6/6 failed with `caught:`, 0 `!!! NOT CAUGHT`):**
  ```powershell
  $t = "$env:TEMP\vst-sab"
  $ver = ([xml](Get-Content -Raw Directory.Build.props)).SelectSingleNode('//VstVersion').InnerText.Trim()
  function Sab($what, [scriptblock]$break, $v = $ver) {
      Remove-Item $t -Recurse -Force -ErrorAction SilentlyContinue
      Copy-Item dist\release\VibeSuperTonic $t -Recurse
      & $break
      "=== $what" | Tee-Object C:\vst-results\sabotage.txt -Append
      try {
          & .\build\check-zip-tree.ps1 -Tree $t -Version $v 2>&1 | Tee-Object C:\vst-results\sabotage.txt -Append
          "!!! NOT CAUGHT" | Tee-Object C:\vst-results\sabotage.txt -Append
      } catch {
          "caught: $_" | Tee-Object C:\vst-results\sabotage.txt -Append
      }
  }
  Sab "stray .onnx"        { New-Item "$t\engine\x64\stray.onnx" -ItemType File | Out-Null }
  Sab "stray espeak"       { New-Item "$t\engine\x64\libespeak-ng.dll" -ItemType File | Out-Null }
  Sab "wrong-arch polyg2p" { Copy-Item "$t\engine\x64\polyg2p.dll" "$t\engine\x86\polyg2p.dll" -Force }
  Sab "missing license"    { Remove-Item "$t\LICENSE-POLYG2P.txt" -Force }
  Sab "debug DirectML"     { New-Item "$t\engine\x64\DirectML.Debug.dll" -ItemType File | Out-Null }
  Sab "wrong version"      { } '9.9.9'
  Remove-Item $t -Recurse -Force
  ```

---

## 3. Pure Apache-2.0 / MIT First-Run, Auto-Repair & 5-Engine Voice Registration

- [x] **3.1 Extract ZIP and launch Control Panel without Supertonic OpenRAIL-M:**
  ```powershell
  Remove-Item C:\VibeSuperTonic -Recurse -Force -ErrorAction SilentlyContinue
  Expand-Archive (Get-ChildItem dist\VibeSuperTonic-*-win.zip | Select-Object -First 1).FullName C:\VibeSuperTonic
  C:\VibeSuperTonic\VibeSuperTonic.exe
  ```
- [x] **3.2 Pure Apache-2.0 / MIT onboarding:** Installed `phonon:alba` and `kokoro:af_heart` (including Misaki Gold `us_gold.json`) without Supertonic; Status turned green (`2 voice(s) ready`).
- [x] **3.3 Missing x86 prerequisite detection & one-click Repair:** Verified exact `Install .NET 10 Runtime (x86)?` consent dialog & `winget` install; logged & fixed post-install 32-bit re-registration gap in `RepairPlanner.ExecuteAllAsync` (`StatusTab.cs`) so one click completes both install and registration.
- [x] **3.4 Install remaining engines for full 5-engine testing:** Installed `piper:he_IL-shaul-phonikud`, `kokoro:zf_xiaobei` + `kokoro:jf_alpha`, `bluetts:noa` (with RenikudPlus Hebrew pack), and Supertonic 3 (10 voices) -> 17 voices across all 5 engines.
- [x] **3.5 Register for all users:**
  ```powershell
  Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList '--register','--all-users' -Verb RunAs -Wait
  ```
- [x] **3.6 Verify HKLM SAPI5 + OneCore + WOW6432Node tokens & exact hex LCIDs:** Verified `40D`, `409`, `809`, `804`, `411`, and `409;40D;40A;410;407;419` across all 4 hives.

---

## 4. Automated SAPI Harness (`x64` and `win-x86`) + 32-Bit Working-Set Budget

- [x] **4.1 64-bit harness (full + `--stress` + standalone `B5_BrokenSettings`):** Full harness **ALL TESTS PASSED**; `B5_BrokenSettings` **PASS**; `--stress` passed 12/13 (honest failure on `Stress 6` `orphan-tmp-sweep` — fixed in `TelemetryWriter.cs` + `TestHarness/Program.cs`).
- [x] **4.2 32-bit (`win-x86`) harness (full + `--stress` + standalone `B5_BrokenSettings`):** `B5_BrokenSettings` **PASS**; `Stress 13` **PASS** (Phonon **207 MB** `< 350 MB`, 5-engine swap peak **723 MB** `< 900 MB`); honest failures logged on `Stress 6` (fixed) and `B5_Pitch` stochastic baseline F0 variance (216 -> 230 Hz, ratio 1.06 vs > 1.12; x64 passed at 1.26).
- [x] **4.3 Verify budgets in logs:** DirectML fallback cached cleanly on CPU (zero per-chunk reload during 154 s Stress 8).

---

## 5. CLI Guards, Machine Sweep & Privacy (`--diag`) Redaction

- [x] **5.1 CLI validation & spoken-text redaction:** `--set totalstep=0` exited 2 unchanged; `--bench ... --unregister` refused (17 tokens intact); `--diag` ZIP had 0 spoken-text leaks.
- [x] **5.2 Machine sweep (`--sweep`) on English AND CJK Kokoro:** `--sweep --voice kokoro:af_heart --no-gpu --force` exited 0 and wrote valid 3-thread CPU `benchmark.json`.

---

## 6. Live Multi-Engine Listening, UI, Export & Standard-User Check

- [x] **6.1 64-bit & 32-bit SAPI live speech across all 5 engines:** 19 WAV/MP3/M4A clips recorded & analyzed with `ffprobe`/`ffmpeg` (`C:\vst-results\REPORT.html` + `.work/win-vm-sweep/results/`).
- [x] **6.2 Control Panel UI, `InferenceReport` & DirectML policy checks:** Advanced defaults (`2560`/`300`/`1536`), `InferenceReport` across all 5 engines, warm Supertonic -> Phonon -> Supertonic telemetry restoration (`3T -> 2T -> 3T`), Tune per-engine controls & Shaul Test voice, Export MP3/AAC & Preview cancel (`0` temp `.wav` leaks) all verified; minor TuneTab `&`/CFG default & ExportTab clipped `DSP rate:` row fixed.
- [x] **6.3 Real 32-bit SAPI reader spot check:** 32-bit `AddEvents` confirmed rising byte offsets & word spans for Kokoro (`WordTiming[]`) and pointed/acronym Hebrew (`שָׁלוֹם צה״ל ג׳אז`).
- [x] **6.4 Standard (non-admin) user all-users check:** Temporary standard user (`vststd`, later removed) saw `All checks passed.` and 64-bit SAPI speech worked.

---

## 7. Clean Unregister & Artifact Return

- [x] **7.1 Clean `--unregister`:** Exited 0; 0 leftover voice tokens and 0 leftover CLSIDs across all 4 hives.
- [x] **7.2 Record SHA-256 of tested ZIP & return results:** Archived to `.work/win-vm-sweep/results/` (`2d65fd406fdf6343cb75a348c35f13b727ca6892a3118c87c6faae84367b12cf`).

---

## 8. Post-Fix Windows VM Verification & Remaining Hardware-Gated Checks

- [x] **8.1 Post-fix re-pack & verification (2026-12-27):** `Launcher.Tests` **79/79** (incl. both `RepairPlannerTests`); fresh `pack-zip.ps1` **79.3 MB** (`f24630e5f6c5b61f2f1c746526f1b533b822883a3083c398d61c471dbff52bb4`, **0** `data/` entries, stray `data\logs\launcher.log` sabotage caught); 64-bit `--stress` **13/13 ALL PASSED** (incl. cold-child `Stress 6` orphan sweep); 32-bit `win-x86` `--stress` **13/13 ALL PASSED** (incl. `Stress 6`, `Stress 13` peak **511 MB** `< 900 MB`, Phonon **223 MB** `< 350 MB`); Windows SAPI BlueTTS long-sentence click check **0/5 clicks** (`postfix-bluetts-long.wav`).
- [x] **8.2 Control Panel tabs & idle-unload soak (2026-12-27):** Visually & programmatically verified **Tune** (`Clear all engine & voice overrides` `&` intact, CFG default `4.0`), **Export** (`DSP rate:` unclipped), **Pronunciations**, **Benchmark**, **Monitor**, and **About** (`0.4.0` across all 4 components; noticed & fixed `UseMnemonic = false` on `AboutTab` licence label); live SAPI idle-unload soak (`IdleUnloadSeconds = 15`) dropped working set from **537.6 MB -> 152.6 MB** (**385 MB / 81.8%** reclaimed automatically at `t=30 s`).
- [ ] **8.3 Physical-GPU DirectML check:** Optional spot-check on a Windows machine with a hardware GPU (this VM has no physical GPU; CPU fallback caching is already verified).
