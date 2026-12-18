# Windows 10 VM pass for 0.3.2

Written 2026-12-18. One sitting on a fresh Windows 10 VM, about two hours, most of
it waiting for builds and the model download. It covers everything in
[0.4.0-PLAN.md](0.4.0-PLAN.md) Batch 2 and Batch 5 item 4 that Linux cannot run.

The rule for every step: write down what you saw, pass or fail. A failure is
a result. Do not work around it and carry on.

Everything goes into `C:\vst-results`. Bring that folder and the ZIP back to the
Linux machine at the end (step 10).

---

## 0. The VM

- Windows 10 22H2, 64-bit, 8 GB RAM, 4 cores, 80 GB disk, sound output working.
- Sign in as the admin account you created during setup.
- **Take a snapshot now, named `clean`.**

## 1. Tools (admin PowerShell)

```powershell
winget install -e --id Microsoft.DotNet.SDK.10
winget install -e --id Git.Git
Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
mkdir C:\vst-results
```

Close and reopen PowerShell so `dotnet` and `git` are on PATH.

**Do not** install the x86 .NET runtime or the Visual C++ redistributables. Step 5
checks that the app finds them missing and installs them itself.

**Take a snapshot, named `tools`.** If anything later goes wrong, roll back to it.

## 2. Source

```powershell
git clone -b Dev https://github.com/Hananel-Hazan/VibeSuperTonic.git C:\src\VibeSuperTonic
cd C:\src\VibeSuperTonic
git log -1 --oneline | Tee-Object C:\vst-results\commit.txt
```

The commit must be `5d5a400` or a later one you pushed. If it is older, stop.

## 3. Build and unit tests

```powershell
dotnet build VibeSuperTonic.slnx -c Release 2>&1 | Tee-Object C:\vst-results\build.txt
dotnet test VibeSuperTonic.slnx -c Release --no-build 2>&1 | Tee-Object C:\vst-results\test.txt
```

- Pass: the build ends `0 Warning(s)` and `0 Error(s)`.
- Pass: every test project says `Passed!`, including `VibeSuperTonic.Launcher.Tests`,
  which has never run anywhere until now.

## 4. Pack the ZIP and check it

```powershell
.\build\pack-zip.ps1 -Version 0.3.2 2>&1 | Tee-Object C:\vst-results\pack.txt
Get-ChildItem dist\release\VibeSuperTonic -Recurse -Filter DirectML.Debug.dll
```

- Pass: the script ends by printing the ZIP path and size. Its tree check runs
  inside it.
- Pass: the second command prints nothing.

Then break the tree check on purpose, four times. Each run **must fail** and name
the problem. A run that passes is a failure of this step.

```powershell
$t = "$env:TEMP\vst-sab"
function Sab($what, [scriptblock]$break, $ver = '0.3.2') {
    Remove-Item $t -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item dist\release\VibeSuperTonic $t -Recurse
    & $break
    "=== $what" | Tee-Object C:\vst-results\sabotage.txt -Append
    try { & .\build\check-zip-tree.ps1 -Tree $t -Version $ver 2>&1 | Tee-Object C:\vst-results\sabotage.txt -Append; "!!! NOT CAUGHT" | Tee-Object C:\vst-results\sabotage.txt -Append }
    catch { "caught: $_" | Tee-Object C:\vst-results\sabotage.txt -Append }
}
Sab "stray .onnx"     { New-Item "$t\engine\x64\stray.onnx" -ItemType File | Out-Null }
Sab "debug DirectML"  { New-Item "$t\engine\x64\DirectML.Debug.dll" -ItemType File | Out-Null }
Sab "stray .pdb"      { New-Item "$t\tools\stray.pdb" -ItemType File | Out-Null }
Sab "wrong version"   { } '9.9.9'
Remove-Item $t -Recurse -Force
```

Pass: four `caught:` lines and no `!!! NOT CAUGHT`.

## 5. Install from the ZIP, like a user

```powershell
Expand-Archive dist\VibeSuperTonic-0.3.2-win.zip C:\VibeSuperTonic
C:\VibeSuperTonic\VibeSuperTonic.exe
```

1. Accept the model licence and let the voices download.
2. The Status tab should show the 32-bit .NET runtime and the Visual C++
   redistributable as missing. Press **Repair all**.
   - Pass: the permission dialog's title names what it is about to install.
   - Pass: each fix is asked for **once**, and registration runs once, not twice.
3. Register **for all users**: Advanced tab, or
   `Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList '--register','--all-users' -Verb RunAs -Wait`.
4. Pass: Status is all green. Screenshot it to `C:\vst-results\status-admin.png`.

## 6. The engine through real SAPI clients

64-bit harness, shipped in the ZIP:

```powershell
$h = 'C:\VibeSuperTonic\tools\VibeSuperTonic.TestHarness.exe'
& $h 2>&1           | Tee-Object C:\vst-results\harness-x64.txt
& $h --stress 2>&1  | Tee-Object C:\vst-results\harness-x64-stress.txt
& $h --batch5 B5_BrokenSettings 2>&1 | Tee-Object C:\vst-results\harness-x64-brokensettings.txt
```

32-bit harness, which is what most screen readers and Balabolka load:

```powershell
cd C:\src\VibeSuperTonic
dotnet publish src\VibeSuperTonic.TestHarness\VibeSuperTonic.TestHarness.csproj -c Release -r win-x86 --no-self-contained
$h86 = 'src\VibeSuperTonic.TestHarness\bin\Release\net10.0-windows\win-x86\publish\VibeSuperTonic.TestHarness.exe'
& $h86 2>&1           | Tee-Object C:\vst-results\harness-x86.txt
& $h86 --stress 2>&1  | Tee-Object C:\vst-results\harness-x86-stress.txt
& $h86 --batch5 B5_BrokenSettings 2>&1 | Tee-Object C:\vst-results\harness-x86-brokensettings.txt
```

Pass: each full run ends `ALL TESTS PASSED`, each stress run reports all passed,
and `B5_BrokenSettings` passes on its own (before 0.3.2 it only passed after
another case had run first).

## 7. Listen

The 64-bit and the 32-bit engine, one sentence each:

```powershell
$say = 'Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.SelectVoice(''VibeSuperTonic M1''); $s.Speak(''The purple elephant counted 4417 apples, then stopped.'')'
powershell -NoProfile -Command $say
C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe -NoProfile -Command $say
```

Pass: both are clear, with no clipped first or last word. Note anything odd.

Optional: Narrator (Settings, Ease of Access, Narrator, choose a VibeSuperTonic
voice) reading a web page for a minute.

## 8. Command line and diagnostics

The app is a window program, so exit codes need `Start-Process`:

```powershell
function vst { $p = Start-Process C:\VibeSuperTonic\VibeSuperTonic.exe -ArgumentList $args -Wait -NoNewWindow -PassThru; "exit $($p.ExitCode)" }
vst --set totalstep=0            | Tee-Object C:\vst-results\cli.txt -Append
vst --bench --text hi --unregister | Tee-Object C:\vst-results\cli.txt -Append
vst --diag --out C:\vst-results\diag.zip | Tee-Object C:\vst-results\cli.txt -Append
```

- Pass: `--set totalstep=0` exits **2** and changes nothing.
- Pass: the `--bench ... --unregister` line is refused as conflicting, and the
  Status tab is still green afterwards (the voices were **not** unregistered).
- Pass: `diag.zip` exists. Then check it holds none of the spoken text:

```powershell
Expand-Archive C:\vst-results\diag.zip $env:TEMP\diag -Force
Get-ChildItem $env:TEMP\diag -Recurse -File | Select-String -Pattern 'elephant' -List
Remove-Item $env:TEMP\diag -Recurse -Force
```

Pass: the `Select-String` line prints nothing.

## 9. Export tab, and the second account

Export tab:

```powershell
(Get-ChildItem $env:TEMP -Filter *.wav -Recurse -ErrorAction SilentlyContinue).Count
```

1. Note that count. Open the Export tab, paste a few paragraphs, press
   **Preview**.
2. While it plays, switch tabs and move the window. Pass: the window keeps
   responding.
3. Cancel the preview, then run the count again. Pass: the same number as before.

Second account:

1. Create a **standard (not admin)** local user, sign in as that user.
2. Run `C:\VibeSuperTonic\VibeSuperTonic.exe`.
3. Pass: Status is green with no repair offered, and the voices are listed.
   Screenshot to `C:\vst-results\status-standard-user.png` (save it somewhere
   the admin account can read, then move it).
4. Run the 64-bit listening line from step 7 as this user. Pass: it speaks.

## 10. Bring it back

Copy to the Linux machine, into
`~/#GitRepos/VibeSuperTonic/.work/0.3.2-release/windows/`:

- the whole `C:\vst-results` folder;
- `C:\src\VibeSuperTonic\dist\VibeSuperTonic-0.3.2-win.zip`, which is the ZIP to
  publish, because it is the one that was tested;
- a line noting anything that looked or sounded wrong, even if every check
  passed.

From that, the winget checksum gets filled in and the release can be tagged.

## What this pass does not cover

- A real DirectML device loss (driver reset). Only the injected one in `--stress`.
- That a read-only install folder now optimises each model once instead of twice
  (`#141`). The code path compiles, but nothing here measures how many passes it
  makes.
- A physical GPU, unless the VM has one passed through.
