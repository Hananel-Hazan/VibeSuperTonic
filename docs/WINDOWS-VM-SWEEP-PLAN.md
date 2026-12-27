# Windows 10 VM One-Sweep Verification Plan

**Status:** Pending next Windows 10 VM session (all Linux builds, 3,078 Linux tests, 3-round static code audit [0 HIGH / 0 MEDIUM / 0 LOW], Linux startup-latency `/boost` pass, and all 6 Windows cross-compile targets are already green).

**Purpose:** Single self-contained plan for an agent running inside a clean Windows 10 22H2 (64-bit) VM to verify **every** Windows-only build, packaging, SAPI 5 (`x64` + `x86`), DirectML fallback, memory ceiling, privacy, and multi-user check from Stages 0A through 5 in one sweep.

**Rules:**
- Write every command transcript and screenshot into `C:\vst-results\`.
- Record PASS or FAIL honestly for each checkbox below. A failure is a result: stop and fix or log it rather than working around it.
- Do **not** install x86 `.NET` or VC++ redistributables before Step 4 (Step 4 tests auto-detection and one-click Repair).

---

## 0. VM Baseline & Toolchain

- [ ] **0.1 Clean snapshot:** Windows 10 22H2 64-bit, >= 8 GB RAM, 4 vCPU, 80 GB disk, audio output enabled. Snapshot named `clean`.
- [ ] **0.2 Install build tools (Admin PowerShell):**
  ```powershell
  winget install -e --id Microsoft.DotNet.SDK.10
  winget install -e --id Git.Git
  winget install -e --id Rustlang.Rustup
  winget install -e --id Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
  Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
  mkdir C:\vst-results -Force
  ```
  Reopen PowerShell so `dotnet`, `git`, `cargo`, and `rustup` are on `PATH`. Take snapshot `tools`.
- [ ] **0.3 Clone / update repo at latest commit:**
  ```powershell
  git clone -b Dev https://github.com/Hananel-Hazan/VibeSuperTonic.git C:\src\VibeSuperTonic
  cd C:\src\VibeSuperTonic
  git log -1 --oneline | Tee-Object C:\vst-results\commit.txt
  ```

---

## 1. Windows Solution Build & Unit Tests

- [ ] **1.1 Full Release build (0 warnings, 0 errors):**
  ```powershell
  dotnet build VibeSuperTonic.slnx -c Release --no-incremental 2>&1 | Tee-Object C:\vst-results\build.txt
  ```
- [ ] **1.2 `Core.Tests` + `Launcher.Tests` (100% green, including `MultiEngineLauncherTests` sparse overlay & default-revert tests):**
  ```powershell
  dotnet test src\VibeSuperTonic.Core.Tests\VibeSuperTonic.Core.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\core-tests.txt
  dotnet test src\VibeSuperTonic.Launcher.Tests\VibeSuperTonic.Launcher.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\launcher-tests.txt
  ```

---

## 2. Build Windows `polyg2p.dll` (`x64` + `x86`), Pack ZIP & Sabotage Tree Checks

- [ ] **2.1 Build both `polyg2p.dll` architectures (`0x8664` + `0x014C`), verify 4 C-ABI exports, `<= 4 MiB` each, and live P/Invoke probe:**
  ```powershell
  .\build\build-polyg2p.ps1 2>&1 | Tee-Object C:\vst-results\polyg2p.txt
  ```
- [ ] **2.2 Compose & pack portable ZIP (runs `check-zip-tree.ps1` automatically: 0 `espeak`/GPL, 0 `.onnx`, 0 `.pdb`, 0 `DirectML.Debug.dll`):**
  ```powershell
  .\build\pack-zip.ps1 2>&1 | Tee-Object C:\vst-results\pack.txt
  ```
- [ ] **2.3 Tree-check sabotage proof (all 6 must fail with `caught:`, 0 `!!! NOT CAUGHT`):**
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

- [ ] **3.1 Extract ZIP and launch Control Panel without Supertonic OpenRAIL-M:**
  ```powershell
  Remove-Item C:\VibeSuperTonic -Recurse -Force -ErrorAction SilentlyContinue
  Expand-Archive (Get-ChildItem dist\VibeSuperTonic-*-win.zip | Select-Object -First 1).FullName C:\VibeSuperTonic
  C:\VibeSuperTonic\VibeSuperTonic.exe
  ```
- [ ] **3.2 Pure Apache-2.0 / MIT onboarding:** Open **Voices** tab (do NOT install Supertonic yet), install `phonon:alba` and `kokoro:af_heart` (verify Misaki Gold lexicon downloads alongside Kokoro), accept UAC token sync. Switch to **Status** tab: verify **Voice engines & models** is green (`2 voice(s) ready`) WITHOUT Supertonic.
- [ ] **3.3 Missing x86 prerequisite detection & one-click Repair:** Press **Repair all** on Status tab. Verify consent dialog titles accurately name x86 `.NET` runtime / VC++ redistributable, each installs once, and registration runs once.
- [ ] **3.4 Install remaining engines for full 5-engine testing:** From **Voices** tab install `piper:he_IL-shaul-phonikud`, one Kokoro CJK voice (`kokoro:zf_xiaobei` or `kokoro:jf_alpha`), one `bluetts:*` voice (with Hebrew RenikudPlus pack ticked), and Supertonic 3 (`M1`).
- [ ] **3.5 Register for all users:**
  ```powershell
  Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList '--register','--all-users' -Verb RunAs -Wait
  ```
- [ ] **3.6 Verify HKLM SAPI5 + OneCore + WOW6432Node tokens & exact hex LCIDs:**
  - `VibeSuperTonic_piper_he_IL-shaul-phonikud` -> `Attributes\Language = 40D`
  - `VibeSuperTonic_kokoro_af_heart` -> `409` (`bf_*` = `809`, `zf_*` = `804`, `jf_*` = `411`)
  - `VibeSuperTonic_phonon_alba` -> `409`
  - `VibeSuperTonic_bluetts_*` -> includes `409` and `40D`
  - Screenshot green Status tab to `C:\vst-results\status-admin.png`.

---

## 4. Automated SAPI Harness (`x64` and `win-x86`) + 32-Bit Working-Set Budget

- [ ] **4.1 64-bit harness (full + `--stress` + standalone `B5_BrokenSettings`):**
  ```powershell
  $h64 = 'C:\VibeSuperTonic\tools\VibeSuperTonic.TestHarness.exe'
  & $h64 2>&1                              | Tee-Object C:\vst-results\harness-x64.txt
  & $h64 --stress 2>&1                     | Tee-Object C:\vst-results\harness-x64-stress.txt
  & $h64 --batch5 B5_BrokenSettings 2>&1   | Tee-Object C:\vst-results\harness-x64-brokensettings.txt
  ```
- [ ] **4.2 32-bit (`win-x86`) harness (full + `--stress` + standalone `B5_BrokenSettings`):**
  ```powershell
  cd C:\src\VibeSuperTonic
  dotnet publish src\VibeSuperTonic.TestHarness\VibeSuperTonic.TestHarness.csproj -c Release -r win-x86 --no-self-contained
  $h86 = 'src\VibeSuperTonic.TestHarness\bin\Release\net10.0-windows\win-x86\publish\VibeSuperTonic.TestHarness.exe'
  & $h86 2>&1                              | Tee-Object C:\vst-results\harness-x86.txt
  & $h86 --stress 2>&1                     | Tee-Object C:\vst-results\harness-x86-stress.txt
  & $h86 --batch5 B5_BrokenSettings 2>&1   | Tee-Object C:\vst-results\harness-x86-brokensettings.txt
  ```
- [ ] **4.3 Verify budgets in logs:**
  - Both x64 and x86 end `ALL TESTS PASSED` and `STRESS SUITE: ALL PASSED` (including `Stress 13`).
  - `harness-x86-stress.txt`: Phonon/Kokoro single-engine startup `< 350 MB`; 3-engine swap peak working set `< 900 MB` (single-active-engine eviction confirmed).
  - Verify `engine.log` on GPU-less VM shows DirectML fallback caches cleanly on CPU (no per-chunk session reload thrash).

---

## 5. CLI Guards, Machine Sweep & Privacy (`--diag`) Redaction

- [ ] **5.1 CLI validation & spoken-text redaction:**
  ```powershell
  function vst { $p = Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList $args -Wait -NoNewWindow -PassThru; "exit $($p.ExitCode)" }
  vst --set totalstep=0                              | Tee-Object C:\vst-results\cli.txt -Append
  vst --bench --text "SECRET_CLI_CANARY_99" --unregister | Tee-Object C:\vst-results\cli.txt -Append
  vst --diag --out C:\vst-results\diag.zip           | Tee-Object C:\vst-results\cli.txt -Append
  ```
  - Pass: `--set totalstep=0` exits **2** and leaves `settings.json` unchanged.
  - Pass: `--bench ... --unregister` is refused as conflicting and voices remain registered.
  - Pass: `--diag` ZIP contains zero spoken text (`SECRET_CLI_CANARY_99`, `elephant`, Hebrew/English utterances):
    ```powershell
    Expand-Archive C:\vst-results\diag.zip $env:TEMP\diag -Force
    Get-ChildItem $env:TEMP\diag -Recurse -File | Select-String -Pattern 'SECRET_CLI_CANARY_99|elephant' -List
    Remove-Item $env:TEMP\diag -Recurse -Force
    ```
    (Must print nothing.)
- [ ] **5.2 Machine sweep (`--sweep`) on English AND CJK Kokoro (if installed):**
  ```powershell
  vst --sweep --voice kokoro:af_heart --no-gpu --force | Tee-Object C:\vst-results\sweep-en.txt
  ```
  - Pass: exits 0, writes valid non-stale `benchmark.json` (`Status` tab & `This machine` panel show profile in force immediately, even if a scoped `TotalStep` override exists).

---

## 6. Live Multi-Engine Listening, UI, Export & Standard-User Check

- [ ] **6.1 64-bit & 32-bit SAPI live speech across all 5 engines:**
  Speak one sentence each in both 64-bit PowerShell and 32-bit `C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe` for Supertonic (`M1`), Phonikud Hebrew (`shaul`), Kokoro (`af_heart` + CJK `zf_*`/`jf_*`), Phonon (`alba`), and BlueTTS V3 (including mixed Hebrew+English). Verify clean pitch/tempo (no 24k/22.05k chipmunk distortion, no clipped edges).
- [ ] **6.2 Control Panel UI, `InferenceReport` & DirectML policy checks:**
  - **Advanced tab defaults:** confirm untouched defaults display `2560 MB` (64-bit) / `750 MB` (32-bit) max resident models and `1536 MB` max ORT opt cache.
  - **Status tab & `--config` truthfulness across active voices:** switch `DefaultVoice` across Supertonic (`M1`), Phonon (`phonon:alba`), Kokoro INT8 vs FP32 (`kokoro:af_heart`), BlueTTS (`bluetts:*`), and unqualified Phonikud-Piper (`he_IL-shaul-phonikud`). Verify `InferenceReport` (`Status` tab and `VibeSuperTonic.exe --config`) reports Phonon and Kokoro INT8 as CPU (`recommended default`, 4 threads on 8+ logical processors), never claims the Supertonic benchmark applies to non-Supertonic engines, and shows live `Provider` in the live-sessions section.
  - **Warm Supertonic switch & watchdog telemetry:** speak Supertonic -> speak Phonon (CPU) -> speak Supertonic again inside one SAPI host; confirm live telemetry restores Supertonic's own provider/threads (not Phonon's CPU 4T) and DirectML watchdog remains intact.
  - **Tune tab:** select `Per engine: Kokoro 82M` (Diffusion Steps disabled, Precision enabled), `Per engine: BlueTTS V3` (CFG scale enabled, Hebrew language preserved), test reverting a non-default global Precision/CFG back to default in a narrower scope, and click **Test voice** on `Shaul (Hebrew)` -> clear Hebrew audio.
  - **Export tab:** export one Kokoro 24 kHz voice and one Phonikud 22.05 kHz voice to MP3 and AAC (verify clean pitch/speed); run **Preview** on a multi-paragraph text, move window while playing (stays responsive), cancel, and verify zero leftover temp `.wav` files in `$env:TEMP`.
- [ ] **6.3 Real 32-bit SAPI reader spot check (Balabolka / NVDA / Narrator):**
  Verify crisp word highlighting with Kokoro 82M (`WordTiming[]`) and pointed/acronym Hebrew (`שָׁלוֹם צה״ל ג׳אז`).
- [ ] **6.4 Standard (non-admin) user all-users check:**
  Sign in as a standard local Windows account, launch `C:\VibeSuperTonic\VibeSuperTonic.exe`, verify Status is green with no repair needed (`C:\vst-results\status-standard-user.png`), and confirm 64-bit SAPI speech works.

---

## 7. Clean Unregister & Artifact Return

- [ ] **7.1 Clean `--unregister`:**
  ```powershell
  Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList '--unregister' -Verb RunAs -Wait
  Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Speech\Voices\Tokens',
                'HKLM:\SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens',
                'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech\Voices\Tokens',
                'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech_OneCore\Voices\Tokens' `
      -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like 'VibeSuperTonic*' }
  ```
  - Pass: prints nothing (zero remaining `VibeSuperTonic*` keys across all 4 hives/views).
- [ ] **7.2 Record SHA-256 of tested ZIP & return results:**
  ```powershell
  Get-FileHash (Get-ChildItem C:\src\VibeSuperTonic\dist\VibeSuperTonic-*-win.zip | Select-Object -First 1).FullName -Algorithm SHA256 | Tee-Object C:\vst-results\zip-sha256.txt
  ```
  Copy `C:\vst-results\` and the tested `VibeSuperTonic-*-win.zip` back to the Linux machine for release publishing and `build/winget/` checksum update.
