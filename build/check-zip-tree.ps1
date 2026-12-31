<#
.SYNOPSIS
    Assert the composed Windows tree before pack-zip.ps1 archives it.

.DESCRIPTION
    The Windows half of what pack-tar.sh asserts about the Linux tree. Until
    0.3.0 the ZIP packer had none of it and tolerated a missing manifest (review
    item 53), so each of these failures shipped silently:

      1. models-manifest.json is missing or holds no files. The Status tab
         verifies and repairs the models against it; without it "Repair all"
         has nothing to fetch, and a fresh install can never get its voices.
      2. A binary reports a version other than the one the ZIP is named after.
         Every binary takes its version from <VstVersion> in
         Directory.Build.props; -Version only names the archive. A mismatch is
         a stale binary that survived a publish, or a release named after a
         number the props file never had — the ZIP would lie about itself.
      3. An engine bitness is incomplete: no engine DLL, no COM host, no
         onnxruntime.dll, or an engine\x86 that is not 32-bit. Skipping x86
         silently breaks every 32-bit SAPI host; a missing onnxruntime.dll is
         a voice that is listed and silent.
      4. models\ holds files. They download on first run behind the OpenRAIL-M
         acceptance; shipping them makes that acceptance a lie.
      5. A .pdb survived in engine\, render\ or tools\.

    A separate script, like build/check-composed-tree.sh, so each assertion can
    be sabotaged against a doctored copy of a tree in a second rather than in a
    two-minute pack. Every failure is reported, then it throws.

.PARAMETER Tree
    The composed folder (pack-zip.ps1's dist\release\VibeSuperTonic).

.PARAMETER Version
    The version the ZIP will be named after.
.PARAMETER IncludeTestHarness
    Verify tools\VibeSuperTonic.TestHarness.dll when set; forbid tools\ when unset.
#>
param(
    [Parameter(Mandatory)][string]$Tree,
    [Parameter(Mandatory)][string]$Version,
    [switch]$IncludeTestHarness
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'PeInspect.psm1') -Force
$failures = [System.Collections.Generic.List[string]]::new()
function Fail([string]$why) { $failures.Add($why) }
function Info([string]$msg) { Write-Host "    $msg" }

if (-not (Test-Path -LiteralPath $Tree -PathType Container)) { throw "no composed tree at $Tree" }

# --- 1. the manifest and voice catalogs ---------------------------------------
$catalogsFile = Join-Path $PSScriptRoot 'catalogs.txt'
if (-not (Test-Path -LiteralPath $catalogsFile)) {
    throw "build\catalogs.txt not found at $catalogsFile"
}
$catalogEntries = @(Get-Content -LiteralPath $catalogsFile | ForEach-Object {
    $line = ($_ -replace '#.*$', '').Trim()
    if ($line) {
        $parts = $line -split ':', 2
        [PSCustomObject]@{
            FileName = $parts[0].Trim()
            Validator = if ($parts.Count -gt 1) { $parts[1].Trim() } else { '' }
        }
    }
})
if ($catalogEntries.Count -eq 0) {
    Fail "build\catalogs.txt defines no catalog entries"
}
foreach ($entry in $catalogEntries) {
    $catPath = Join-Path $Tree $entry.FileName
    if (-not (Test-Path -LiteralPath $catPath)) {
        Fail "$($entry.FileName) is missing from the tree"
        continue
    }
    try {
        $catJson = Get-Content -Raw -LiteralPath $catPath | ConvertFrom-Json
        if (-not $entry.Validator) {
            $files = @($catJson.files)
            if ($files.Count -eq 0) { Fail "$($entry.FileName) lists no files" }
            else { Info "manifest ($($entry.FileName)): $($files.Count) files" }
        } else {
            $voices = @($catJson.voices)
            if ($voices.Count -eq 0) { Fail "$($entry.FileName) lists no voices" }
            else { Info "$($entry.FileName): $($voices.Count) voices" }
        }
    } catch {
        Fail "$($entry.FileName) does not parse: $($_.Exception.Message)"
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $Tree 'LICENSE-POLYG2P.txt'))) {
    Fail "LICENSE-POLYG2P.txt is missing from the tree (Apache-2.0 NOTICE required beside polyg2p.dll)"
}
$licenseModelsPath = Join-Path $Tree 'LICENSE-MODELS.txt'
if (-not (Test-Path -LiteralPath $licenseModelsPath)) {
    Fail "LICENSE-MODELS.txt is missing from the tree"
} else {
    $licenseModelsText = Get-Content -Raw -LiteralPath $licenseModelsPath
    if ($licenseModelsText -match '(?i)espeak|gpl') {
        Fail "LICENSE-MODELS.txt must be platform-neutral with zero eSpeak/GPL references"
    }
}

# --- 2. one version, read off the files in the box ----------------------------
function ProductVersion([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return "MISSING" }
    $v = (Get-Item -LiteralPath $path).VersionInfo.ProductVersion
    if (-not $v) { return "NONE" }
    $plus = $v.IndexOf('+')     # the SDK appends +<commit>; provenance, not version
    if ($plus -ge 0) { $v = $v.Substring(0, $plus) }
    return $v.Trim()
}
$launcher = Join-Path $Tree 'VibeSuperTonic.exe'
$dataDir = Join-Path $Tree 'data'
$preDataFiles = @(Get-ChildItem -LiteralPath $dataDir -Recurse -File -ErrorAction SilentlyContinue)
if ($preDataFiles.Count -gt 0) {
    Fail "data\ holds $($preDataFiles.Count) file(s), first $($preDataFiles[0].FullName.Substring($Tree.Length + 1)): runtime logs/settings must not ship in the ZIP"
}
$asked = "MISSING"
if (Test-Path -LiteralPath $launcher) {
    # Asked of the program from an isolated temp copy so $Tree stays strictly
    # read-only (VibeSuperTonic.exe writes data\logs\launcher.log beside itself).
    $probeDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vst-zip-probe-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $probeDir -Force | Out-Null
    try {
        $probeExe = Join-Path $probeDir 'VibeSuperTonic.exe'
        Copy-Item -LiteralPath $launcher -Destination $probeExe -Force
        $psi = [System.Diagnostics.ProcessStartInfo]::new($probeExe, '--version')
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true
        $proc = [System.Diagnostics.Process]::Start($psi)
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(30000)) {
            try { $proc.Kill() } catch { }
            $asked = "DID NOT EXIT"
        } else {
            $proc.WaitForExit()
            $asked = $stdout.Result.Trim()
            if (-not $asked) {
                $errText = $stderr.Result.Trim()
                $asked = if ($errText) { "NO OUTPUT (exit $($proc.ExitCode)): $errText" } else { "NO OUTPUT (exit $($proc.ExitCode))" }
            }
        }
        $proc.Dispose()
    } finally {
        Remove-Item -LiteralPath $probeDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
$versions = [ordered]@{
    'VibeSuperTonic.exe --version'                = $asked
    'engine\x64\VibeSuperTonic.Engine.dll'         = ProductVersion (Join-Path $Tree 'engine\x64\VibeSuperTonic.Engine.dll')
    'engine\x64\VibeSuperTonic.Windows.Common.dll' = ProductVersion (Join-Path $Tree 'engine\x64\VibeSuperTonic.Windows.Common.dll')
    'engine\x86\VibeSuperTonic.Engine.dll'         = ProductVersion (Join-Path $Tree 'engine\x86\VibeSuperTonic.Engine.dll')
    'engine\x86\VibeSuperTonic.Windows.Common.dll' = ProductVersion (Join-Path $Tree 'engine\x86\VibeSuperTonic.Windows.Common.dll')
    'render\VibeSuperTonic.RenderHost.dll'          = ProductVersion (Join-Path $Tree 'render\VibeSuperTonic.RenderHost.dll')
    'render\VibeSuperTonic.Windows.Common.dll'      = ProductVersion (Join-Path $Tree 'render\VibeSuperTonic.Windows.Common.dll')
}
$toolsDir = Join-Path $Tree 'tools'
if ($IncludeTestHarness) {
    $versions['tools\VibeSuperTonic.TestHarness.dll'] = ProductVersion (Join-Path $Tree 'tools\VibeSuperTonic.TestHarness.dll')
} elseif (Test-Path -LiteralPath $toolsDir) {
    Fail "tools\ must not be present unless -IncludeTestHarness is set"
}
foreach ($k in $versions.Keys) {
    Info ("{0,-38} {1}" -f $k, $versions[$k])
    if ($versions[$k] -ne $Version) {
        Fail "$k reports '$($versions[$k])' but the ZIP would be named $Version. The binaries take their version from <VstVersion> in Directory.Build.props: change it there and rebuild, do not rename the ZIP"
    }
}

# --- 3. both engine bitnesses, complete ---------------------------------------
$maxPolyg2pBytes = 4 * 1024 * 1024
foreach ($arch in @(@{ Dir = 'x64'; Machine = 0x8664 }, @{ Dir = 'x86'; Machine = 0x014C })) {
    $dir = Join-Path $Tree "engine\$($arch.Dir)"
    foreach ($f in 'VibeSuperTonic.Engine.dll', 'VibeSuperTonic.Engine.comhost.dll', 'VibeSuperTonic.Windows.Common.dll', 'onnxruntime.dll', 'polyg2p.dll') {
        $p = Join-Path $dir $f
        if (-not (Test-Path -LiteralPath $p)) { Fail "engine\$($arch.Dir)\$f is missing"; continue }
    }
    foreach ($native in 'onnxruntime.dll', 'polyg2p.dll') {
        $np = Join-Path $dir $native
        if (Test-Path -LiteralPath $np) {
            try {
                $pe = Get-PeInfo -Path $np
                if ($pe.Machine -ne $arch.Machine) {
                    Fail ("engine\{0}\{1} is machine 0x{2:X4}, expected 0x{3:X4}" -f $arch.Dir, $native, $pe.Machine, $arch.Machine)
                } else {
                    Info ("engine\{0}\{1} machine 0x{2:X4}" -f $arch.Dir, $native, $pe.Machine)
                }
            } catch {
                Fail ("engine\{0}\{1} is not a valid PE image: {2}" -f $arch.Dir, $native, $_.Exception.Message)
            }
        }
    }
    $pg = Join-Path $dir 'polyg2p.dll'
    if (Test-Path -LiteralPath $pg) {
        $pgLen = (Get-Item -LiteralPath $pg).Length
        if ($pgLen -gt $maxPolyg2pBytes) {
            Fail ("engine\{0}\polyg2p.dll is {1:N2} MiB, over the 4 MiB budget" -f $arch.Dir, ($pgLen / 1MB))
        }
        try {
            $syms = (Get-PeInfo -Path $pg).Exports
            foreach ($sym in 'polyg2p_create', 'polyg2p_phonemize', 'polyg2p_free_string', 'polyg2p_destroy') {
                if (-not $syms.Contains($sym)) {
                    Fail "engine\$($arch.Dir)\polyg2p.dll is missing C-ABI export '$sym'"
                }
            }
        } catch {
            Fail ("engine\{0}\polyg2p.dll export check failed: {1}" -f $arch.Dir, $_.Exception.Message)
        }
    }
}
foreach ($rf in 'VibeSuperTonic.RenderHost.dll', 'VibeSuperTonic.Windows.Common.dll') {
    $rp = Join-Path $Tree "render\$rf"
    if (-not (Test-Path -LiteralPath $rp)) { Fail "render\$rf is missing" }
}

# --- 4. no models anywhere in the tree ------------------------------------------
$shippedModels = @(Get-ChildItem -LiteralPath (Join-Path $Tree 'models') -Recurse -File -ErrorAction SilentlyContinue)
if ($shippedModels.Count -gt 0) {
    Fail "models\ holds $($shippedModels.Count) file(s), first $($shippedModels[0].FullName.Substring($Tree.Length + 1)): models download behind the OpenRAIL-M acceptance and must not ship"
} else {
    Info "models\: empty"
}
$strayOnnx = @(Get-ChildItem -LiteralPath $Tree -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '*.onnx' -or $_.Name -like '*.onnx_data' })
if ($strayOnnx.Count -gt 0) {
    Fail "tree holds $($strayOnnx.Count) .onnx/.onnx_data file(s), first $($strayOnnx[0].FullName.Substring($Tree.Length + 1)): model weights must not ship anywhere in the ZIP"
}

# --- 5. no debug symbols or debug DLLs where the packer strips them -------------
foreach ($sub in 'engine', 'render', 'tools') {
    $pdbs = @(Get-ChildItem -LiteralPath (Join-Path $Tree $sub) -Recurse -Filter *.pdb -File -ErrorAction SilentlyContinue)
    if ($pdbs.Count -gt 0) { Fail "$sub\ still holds $($pdbs.Count) .pdb file(s)" }
}
$debugDml = @(Get-ChildItem -LiteralPath (Join-Path $Tree 'engine') -Recurse -Filter DirectML.Debug.dll -File -ErrorAction SilentlyContinue)
if ($debugDml.Count -gt 0) {
    Fail "engine\ holds $($debugDml.Count) DirectML.Debug.dll file(s); debug binaries must not ship"
}

# --- 6. pure MIT + Apache-2.0 Windows ZIP: zero eSpeak NG / GPL payload --------
$strayEspeak = @(Get-ChildItem -LiteralPath $Tree -Recurse -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'espeak' })
if ($strayEspeak.Count -gt 0) {
    Fail "tree holds $($strayEspeak.Count) eSpeak/GPL item(s), first $($strayEspeak[0].FullName.Substring($Tree.Length + 1)): Windows ZIP must remain 100% MIT + Apache-2.0 (zero espeak-ng)"
} else {
    Info "espeak/GPL check: clean (0 files)"
}

if ($failures.Count -gt 0) {
    $list = ($failures | ForEach-Object { " - $_" }) -join [Environment]::NewLine
    throw "The composed tree failed $($failures.Count) check(s):$([Environment]::NewLine)$list"
}
Write-Host "    composed tree: all checks passed"
