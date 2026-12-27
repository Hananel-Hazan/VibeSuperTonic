# Windows 10 VM Verification Checklist — Stage 5 (Multi-Engine SAPI 5)

One sitting on a clean Windows 10 22H2 (64-bit) VM with working audio. Covers every
Windows-only runtime check from [MULTI-ENGINE-PLAN.md](MULTI-ENGINE-PLAN.md) Stage 5
that Linux cannot execute natively.

Rule for every step: record pass or fail honestly in `C:\vst-results`. A failure is
a result — do not work around it and continue.

---

## 0. VM Baseline

- Windows 10 22H2 64-bit, 8 GB RAM, 4 vCPU, 80 GB disk, audio enabled.
- Take a snapshot named `clean`.

## 1. Toolchain Setup (Admin PowerShell)

```powershell
winget install -e --id Microsoft.DotNet.SDK.10
winget install -e --id Git.Git
winget install -e --id Rustlang.Rustup
winget install -e --id Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
mkdir C:\vst-results
```

Reopen PowerShell so `dotnet`, `git`, `cargo`, and `rustup` are on `PATH`.
Do **not** install the x86 .NET runtime or Visual C++ redistributables yet (Step 6 checks auto-detection).
Take a snapshot named `tools`.

## 2. Clone Source

```powershell
git clone -b Dev https://github.com/Hananel-Hazan/VibeSuperTonic.git C:\src\VibeSuperTonic
cd C:\src\VibeSuperTonic
git log -1 --oneline | Tee-Object C:\vst-results\commit.txt
```

## 3. Build & Unit Tests (Windows)

```powershell
dotnet build VibeSuperTonic.slnx -c Release 2>&1 | Tee-Object C:\vst-results\build.txt
dotnet test src\VibeSuperTonic.Core.Tests\VibeSuperTonic.Core.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\core-tests.txt
dotnet test src\VibeSuperTonic.Launcher.Tests\VibeSuperTonic.Launcher.Tests.csproj -c Release --nologo 2>&1 | Tee-Object C:\vst-results\launcher-tests.txt
```

- Pass: 0 warnings, 0 errors across all projects.
- Pass: `Core.Tests` and `Launcher.Tests` (including `MultiEngineLauncherTests`) 100% green.

## 4. Build Windows `polyg2p.dll` (x64 + x86) & Pack ZIP

```powershell
.\build\build-polyg2p.ps1 2>&1 | Tee-Object C:\vst-results\polyg2p.txt
.\build\pack-zip.ps1 2>&1 | Tee-Object C:\vst-results\pack.txt
```

- Pass: `build-polyg2p.ps1` builds both `x86_64-pc-windows-msvc` (`0x8664`) and `i686-pc-windows-msvc` (`0x014C`), verifies all 4 C-ABI exports, size `<= 4 MiB` each, and passes the live P/Invoke probe.
- Pass: `pack-zip.ps1` completes cleanly and `check-zip-tree.ps1` passes all 6 checks (including 0 `espeak` / GPL files and 0 `.onnx` weights).

### Tree-Check Sabotage Verification (Must All Fail!)

```powershell
$t = "$env:TEMP\vst-sab"
$ver = ([xml](Get-Content -Raw Directory.Build.props)).SelectSingleNode('//VstVersion').InnerText.Trim()
function Sab($what, [scriptblock]$break, $v = $ver) {
    Remove-Item $t -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item dist\release\VibeSuperTonic $t -Recurse
    & $break
    "=== $what" | Tee-Object C:\vst-results\sabotage.txt -Append
    try { & .\build\check-zip-tree.ps1 -Tree $t -Version $v 2>&1 | Tee-Object C:\vst-results\sabotage.txt -Append; "!!! NOT CAUGHT" | Tee-Object C:\vst-results\sabotage.txt -Append }
    catch { "caught: $_" | Tee-Object C:\vst-results\sabotage.txt -Append }
}
Sab "stray .onnx"       { New-Item "$t\engine\x64\stray.onnx" -ItemType File | Out-Null }
Sab "stray espeak"      { New-Item "$t\engine\x64\libespeak-ng.dll" -ItemType File | Out-Null }
Sab "wrong-arch polyg2p"{ Copy-Item "$t\engine\x64\polyg2p.dll" "$t\engine\x86\polyg2p.dll" -Force }
Sab "missing license"   { Remove-Item "$t\LICENSE-POLYG2P.txt" -Force }
Sab "debug DirectML"    { New-Item "$t\engine\x64\DirectML.Debug.dll" -ItemType File | Out-Null }
Sab "wrong version"     { } '9.9.9'
Remove-Item $t -Recurse -Force
```

- Pass: 6 `caught:` lines and 0 `!!! NOT CAUGHT`.

## 5. Pure Apache-2.0 / MIT First-Run (No OpenRAIL-M Required)

```powershell
Expand-Archive dist\VibeSuperTonic-*-win.zip C:\VibeSuperTonic
C:\VibeSuperTonic\VibeSuperTonic.exe
```

1. Open the **Voices** tab (do **not** download Supertonic yet).
2. Install one **Phonon 31M** voice (e.g. `alba`, Apache-2.0) and one **Kokoro 82M** voice (e.g. `af_heart`, Apache-2.0, verify Misaki Gold lexicon downloads alongside it).
3. Accept the UAC prompt to sync SAPI voice tokens.
4. Switch to the **Status** tab:
   - Pass: **Voice engines & models** shows green (`2 voice(s) ready`) WITHOUT requiring Supertonic OpenRAIL-M.
   - Install the x86 .NET runtime and VC++ redistributable via **Repair all** when prompted.
5. Also install one **Phonikud Hebrew** voice (`he_IL-shaul-phonikud`), one **BlueTTS V3** voice (with Hebrew pack ticked), and **Supertonic 3** so all 5 engines are installed for Steps 6–8.
6. Verify HKLM SAPI tokens (`HKLM\SOFTWARE\Microsoft\Speech\Voices\Tokens` and `WOW6432Node` mirror):
   - Pass: `VibeSuperTonic_piper_he_IL-shaul-phonikud` has `Attributes\Language = 40D`.
   - Pass: `VibeSuperTonic_kokoro_af_heart` has `Attributes\Language = 409` (and `zf_*` = `804`, `jf_*` = `411`, `bf_*` = `809` if installed).
   - Pass: `VibeSuperTonic_bluetts_*` lists `409;40D;...`.

## 6. Automated SAPI Harness (x64 & x86, Including 32-bit Working-Set Cap)

```powershell
$h64 = 'C:\VibeSuperTonic\tools\VibeSuperTonic.TestHarness.exe'
& $h64 2>&1          | Tee-Object C:\vst-results\harness-x64.txt
& $h64 --stress 2>&1 | Tee-Object C:\vst-results\harness-x64-stress.txt

cd C:\src\VibeSuperTonic
dotnet publish src\VibeSuperTonic.TestHarness\VibeSuperTonic.TestHarness.csproj -c Release -r win-x86 --no-self-contained
$h86 = 'src\VibeSuperTonic.TestHarness\bin\Release\net10.0-windows\win-x86\publish\VibeSuperTonic.TestHarness.exe'
& $h86 2>&1          | Tee-Object C:\vst-results\harness-x86.txt
& $h86 --stress 2>&1 | Tee-Object C:\vst-results\harness-x86-stress.txt
```

- Pass: both x64 and x86 full runs end `ALL TESTS PASSED`.
- Pass: both x64 and x86 `--stress` runs end `STRESS SUITE: ALL PASSED`, including `Stress 13: multi-engine voices + 32-bit working-set budget`.
- Pass: in `harness-x86-stress.txt`, single-engine startup for Phonon/Kokoro is `< 350 MB` and multi-engine 3-way swap peak working set stays `< 900 MB` (single-active-engine eviction confirmed).

## 7. Live Multi-Engine Listening & UI Verification

1. **Tune tab:** select `Per engine: Kokoro 82M` (verify Diffusion Steps disabled, Precision enabled), `Per engine: BlueTTS V3` (verify CFG scale enabled), and `Per voice: VibeSuperTonic Shaul (Hebrew)` -> click **Test voice** -> verify clear Hebrew audio plays.
2. **Export tab:** export one Kokoro 24 kHz voice and one Phonikud 22.05 kHz voice to MP3 and AAC -> verify clean pitch/tempo (dynamic resampling 24k/22.05k -> 44.1k, no chipmunk/slowdown).
3. **32-bit SAPI host check (SysWOW64 PowerShell / Balabolka / NVDA):**
   - Speak one sentence with each of the 5 engines in 32-bit `C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe`.
   - Verify crisp, accurate word highlighting in Balabolka with Kokoro 82M (`WordTiming[]`) and Hebrew Phonikud (`צה"ל`, niqqud, geresh).

## 8. Clean Unregister & Token Removal

```powershell
Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList '--unregister' -Verb RunAs -Wait
Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Speech\Voices\Tokens',
              'HKLM:\SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens',
              'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech\Voices\Tokens',
              'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech_OneCore\Voices\Tokens' `
    -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like 'VibeSuperTonic*' }
```

- Pass: zero `VibeSuperTonic*` registry keys remain across all 4 hives/views.
