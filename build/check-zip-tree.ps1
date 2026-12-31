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
#>
param(
    [Parameter(Mandatory)][string]$Tree,
    [Parameter(Mandatory)][string]$Version
)

$ErrorActionPreference = 'Stop'
$failures = [System.Collections.Generic.List[string]]::new()
function Fail([string]$why) { $failures.Add($why) }
function Info([string]$msg) { Write-Host "    $msg" }

if (-not (Test-Path -LiteralPath $Tree -PathType Container)) { throw "no composed tree at $Tree" }

# --- 1. the manifest ----------------------------------------------------------
$manifest = Join-Path $Tree 'models-manifest.json'
if (-not (Test-Path -LiteralPath $manifest)) {
    Fail "models-manifest.json is missing from the tree: the Status tab cannot fetch or verify the models"
} else {
    try {
        $json = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
        $entries = @($json.files)
        if ($entries.Count -eq 0) { Fail "models-manifest.json lists no files" }
        else { Info "manifest: $($entries.Count) files" }
    } catch {
        Fail "models-manifest.json does not parse: $($_.Exception.Message)"
    }
}

foreach ($catName in @('piper-voices.json', 'kokoro-voices.json', 'phonon-voices.json', 'bluetts-voices.json')) {
    $catPath = Join-Path $Tree $catName
    if (-not (Test-Path -LiteralPath $catPath)) {
        Fail "$catName is missing from the tree"
    } else {
        try {
            $catJson = Get-Content -Raw -LiteralPath $catPath | ConvertFrom-Json
            $catVoices = @($catJson.voices)
            if ($catVoices.Count -eq 0) { Fail "$catName lists no voices" }
            else { Info "${catName}: $($catVoices.Count) voices" }
        } catch {
            Fail "$catName does not parse: $($_.Exception.Message)"
        }
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $Tree 'LICENSE-POLYG2P.txt'))) {
    Fail "LICENSE-POLYG2P.txt is missing from the tree (Apache-2.0 NOTICE required beside polyg2p.dll)"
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
$hadDataDir = Test-Path -LiteralPath $dataDir
$asked = "MISSING"
if (Test-Path -LiteralPath $launcher) {
    # Asked of the program, as pack-tar.sh asks its binaries: the file's resource
    # and the program's own answer are different claims, and the user sees the
    # second one in --version and the About tab.
    #
    # Through Process with stdout redirected, not '&': VibeSuperTonic.exe is a
    # GUI-subsystem program, and '& exe --version 2>$null' measured as returning
    # nothing at all — the same exe that answers 0.3.0 this way (review item 52).
    $psi = [System.Diagnostics.ProcessStartInfo]::new($launcher, '--version')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    # Both streams read asynchronously, then a bounded wait. ReadToEnd() first
    # waited for the process to exit, so the timeout could never fire and a
    # launcher that hung hung the pack; and stderr, redirected and never read,
    # could fill its pipe and block the child. Measured 2026-11-20 with a
    # stand-in that never exits: still running after 90 s before this change.
    $stdout = $proc.StandardOutput.ReadToEndAsync()
    $stderr = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit(30000)) {
        try { $proc.Kill() } catch { }
        $asked = "DID NOT EXIT"
    } else {
        $proc.WaitForExit()     # lets the redirected streams finish
        $asked = $stdout.Result.Trim()
        if (-not $asked) {
            $errText = $stderr.Result.Trim()
            $asked = if ($errText) { "NO OUTPUT (exit $($proc.ExitCode)): $errText" } else { "NO OUTPUT (exit $($proc.ExitCode))" }
        }
    }
    $proc.Dispose()
    # Running VibeSuperTonic.exe --version creates data\logs\launcher.log inside $Tree;
    # remove the probe-created data directory so the staged ZIP stays 100% clean.
    if (-not $hadDataDir -and (Test-Path -LiteralPath $dataDir)) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force -ErrorAction SilentlyContinue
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
    'tools\VibeSuperTonic.TestHarness.dll'         = ProductVersion (Join-Path $Tree 'tools\VibeSuperTonic.TestHarness.dll')
}
foreach ($k in $versions.Keys) {
    Info ("{0,-38} {1}" -f $k, $versions[$k])
    if ($versions[$k] -ne $Version) {
        Fail "$k reports '$($versions[$k])' but the ZIP would be named $Version. The binaries take their version from <VstVersion> in Directory.Build.props: change it there and rebuild, do not rename the ZIP"
    }
}

# --- 3. both engine bitnesses, complete ---------------------------------------
function PeMachine([string]$path) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 0x40) { return 0 }
    if ([BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) { return 0 } # MZ
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $bytes.Length) { return 0 }
    if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) { return 0 } # PE\0\0
    return [BitConverter]::ToUInt16($bytes, $peOffset + 4)
}
function PeExports([string]$path) {
    $empty = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 0x40 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) { return ,$empty }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 24) -gt $bytes.Length) { return ,$empty }
    if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) { return ,$empty }
    $numSections = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $optSize = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optStart = $peOffset + 24
    if ($optSize -lt 2 -or ($optStart + $optSize) -gt $bytes.Length) { return ,$empty }
    $magic = [BitConverter]::ToUInt16($bytes, $optStart)
    if ($magic -eq 0x20B) {
        $numRvaOff = $optStart + 108
        $exportDirOffset = $optStart + 112
    } elseif ($magic -eq 0x10B) {
        $numRvaOff = $optStart + 92
        $exportDirOffset = $optStart + 96
    } else { return ,$empty }
    if (($exportDirOffset + 8) -gt ($optStart + $optSize) -or ($exportDirOffset + 8) -gt $bytes.Length) { return ,$empty }
    if ([BitConverter]::ToUInt32($bytes, $numRvaOff) -lt 1) { return ,$empty }
    $exportRva = [BitConverter]::ToUInt32($bytes, $exportDirOffset)
    if ($exportRva -eq 0) { return ,$empty }
    $sections = @()
    $secStart = $optStart + $optSize
    if (($secStart + ($numSections * 40)) -gt $bytes.Length) { return ,$empty }
    for ($i = 0; $i -lt $numSections; $i++) {
        $off = $secStart + ($i * 40)
        $sections += [PSCustomObject]@{
            VirtualSize = [BitConverter]::ToUInt32($bytes, $off + 8)
            VirtualAddr = [BitConverter]::ToUInt32($bytes, $off + 12)
            RawSize     = [BitConverter]::ToUInt32($bytes, $off + 16)
            RawPtr      = [BitConverter]::ToUInt32($bytes, $off + 20)
        }
    }
    function MapRva([uint32]$rva) {
        foreach ($s in $sections) {
            if ($rva -ge $s.VirtualAddr -and ($rva - $s.VirtualAddr) -lt $s.RawSize) {
                $mapped = [int64]($rva - $s.VirtualAddr) + [int64]$s.RawPtr
                if ($mapped -ge 0 -and $mapped -lt $bytes.Length) { return [int]$mapped }
            }
        }
        return -1
    }
    $expOff = MapRva $exportRva
    if ($expOff -lt 0 -or ($expOff + 40) -gt $bytes.Length) { return ,$empty }
    $numNames = [BitConverter]::ToUInt32($bytes, $expOff + 24)
    $namesOff = MapRva ([BitConverter]::ToUInt32($bytes, $expOff + 32))
    if ($namesOff -lt 0) { return ,$empty }
    $out = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt $numNames; $i++) {
        $entryOff = $namesOff + ($i * 4)
        if ($entryOff -lt 0 -or ($entryOff + 4) -gt $bytes.Length) { break }
        $nameOff = MapRva ([BitConverter]::ToUInt32($bytes, $entryOff))
        if ($nameOff -lt 0) { continue }
        $end = $nameOff
        while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) { $end++ }
        [void]$out.Add([System.Text.Encoding]::ASCII.GetString($bytes, $nameOff, $end - $nameOff))
    }
    # Unary comma preserves HashSet[string] instead of PowerShell unrolling its elements.
    return ,$out
}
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
            $m = PeMachine $np
            if ($m -ne $arch.Machine) {
                Fail ("engine\{0}\{1} is machine 0x{2:X4}, expected 0x{3:X4}" -f $arch.Dir, $native, $m, $arch.Machine)
            } else {
                Info ("engine\{0}\{1} machine 0x{2:X4}" -f $arch.Dir, $native, $m)
            }
        }
    }
    $pg = Join-Path $dir 'polyg2p.dll'
    if (Test-Path -LiteralPath $pg) {
        $pgLen = (Get-Item -LiteralPath $pg).Length
        if ($pgLen -gt $maxPolyg2pBytes) {
            Fail ("engine\{0}\polyg2p.dll is {1:N2} MiB, over the 4 MiB budget" -f $arch.Dir, ($pgLen / 1MB))
        }
        $syms = PeExports $pg
        foreach ($sym in 'polyg2p_create', 'polyg2p_phonemize', 'polyg2p_free_string', 'polyg2p_destroy') {
            if (-not $syms.Contains($sym)) {
                Fail "engine\$($arch.Dir)\polyg2p.dll is missing C-ABI export '$sym'"
            }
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
