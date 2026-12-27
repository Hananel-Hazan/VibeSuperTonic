<#
.SYNOPSIS
    Build the stripped Rust C-ABI polyg2p.dll for BOTH Windows x64 and x86,
    and compose build\polyg2p-win-out\ for build\pack-zip.ps1.

.DESCRIPTION
    Apache-2.0, zero eSpeak NG or GPL code or data. Pins maxmelichov/polyg2p to
    the exact commit recorded in build/polyg2p-ffi/Cargo.toml and Cargo.lock,
    builds both x86_64-pc-windows-msvc and i686-pc-windows-msvc with --locked,
    verifies PE machine headers (0x8664 / 0x014C), all 4 C-ABI exports, <= 4 MiB
    per DLL, and runs a live P/Invoke probe on the 64-bit DLL.

    Run before build/pack-zip.ps1; pack-zip.ps1 refuses to ship a missing or
    stale polyg2p payload.
#>
param(
    [string]$OutDir,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'

$Pin = 'cbb613499adcda2d3039861c7d347c902e60fbd0'
$RepoUrl = 'https://github.com/maxmelichov/polyg2p.git'
$MaxBytesPerDll = 4 * 1024 * 1024

$root = Split-Path -Parent $PSScriptRoot
$ffiDir = Join-Path $root 'build\polyg2p-ffi'
if (-not $OutDir) { $OutDir = Join-Path $root 'build\polyg2p-win-out' }

function Step($msg) { Write-Host "`n>>> $msg" -ForegroundColor Cyan }
function Info($msg) { Write-Host "    $msg" }

# Windows PowerShell 5.1 promotes native stderr lines to terminating errors when
# $ErrorActionPreference = 'Stop' and the caller merges stderr (2>&1 | Tee-Object).
# git, rustup, and cargo write normal progress to stderr, so run them under
# Continue and fail strictly on non-zero $LASTEXITCODE.
function Invoke-Native([string]$Exe, [string[]]$ArgList, [switch]$AllowFailure) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $global:LASTEXITCODE = 0
        & $Exe @ArgList
        $rc = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
    if (-not $AllowFailure -and $rc -ne 0) {
        throw "$Exe $($ArgList -join ' ') failed with exit code $rc"
    }
    return $rc
}

foreach ($tool in 'cargo', 'rustc', 'rustup', 'git') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        throw "$tool is required on PATH to build polyg2p.dll"
    }
}

# Ensure Cargo.toml and Cargo.lock agree with $Pin.
$tomlPath = Join-Path $ffiDir 'Cargo.toml'
$lockPath = Join-Path $ffiDir 'Cargo.lock'
$tomlText = Get-Content -Raw -LiteralPath $tomlPath
if ($tomlText -notmatch "rev\s*=\s*`"$Pin`"") {
    throw "build/polyg2p-ffi/Cargo.toml does not pin polyg2p rev $Pin"
}
if (-not (Test-Path -LiteralPath $lockPath)) {
    throw "build/polyg2p-ffi/Cargo.lock is missing — commit the lockfile for reproducible builds"
}
$lockText = Get-Content -Raw -LiteralPath $lockPath
if (-not $lockText.Contains("rev=$Pin#$Pin")) {
    throw "build/polyg2p-ffi/Cargo.lock does not pin polyg2p rev $Pin"
}

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$srcDir = Join-Path $OutDir 'src'
$targetDir = Join-Path $OutDir 'target'
$x64Out = Join-Path $OutDir 'x64'
$x86Out = Join-Path $OutDir 'x86'

if ($Clean) {
    foreach ($d in $targetDir, $x64Out, $x86Out) {
        if (Test-Path -LiteralPath $d) { Remove-Item -Recurse -Force -LiteralPath $d }
    }
}

# ------------------------------------------------------------------ source (LICENSE + NOTICE)
Step "Verifying maxmelichov/polyg2p source at $Pin"
if (-not (Test-Path -LiteralPath (Join-Path $srcDir '.git'))) {
    Invoke-Native 'git' @('clone', '--filter=blob:none', $RepoUrl, $srcDir) | Out-Null
}
if ((Invoke-Native 'git' @('-C', $srcDir, 'checkout', '-q', $Pin) -AllowFailure) -ne 0) {
    Invoke-Native 'git' @('-C', $srcDir, 'fetch', '-q', 'origin', $Pin) | Out-Null
    Invoke-Native 'git' @('-C', $srcDir, 'checkout', '-q', $Pin) | Out-Null
}
$fullSha = (& git -C $srcDir rev-parse HEAD)
if ($LASTEXITCODE) { throw "git rev-parse HEAD failed in $srcDir" }
$fullSha = "$fullSha".Trim()
if ($fullSha -ne $Pin) { throw "polyg2p checkout is at '$fullSha', expected $Pin" }
$dirty = (& git -C $srcDir status --porcelain --untracked-files=no)
if ($LASTEXITCODE) { throw "git status failed in $srcDir" }
if ($dirty) { throw "polyg2p checkout at $srcDir has local modifications" }
foreach ($reqFile in 'LICENSE', 'NOTICE') {
    if (-not (Test-Path -LiteralPath (Join-Path $srcDir $reqFile))) {
        throw "polyg2p checkout is missing $reqFile"
    }
}
Info "verified $fullSha"

# ------------------------------------------------------------------ Rust targets
$targets = @(
    @{ Triple = 'x86_64-pc-windows-msvc'; Arch = 'x64'; Machine = 0x8664; DestDir = $x64Out },
    @{ Triple = 'i686-pc-windows-msvc';   Arch = 'x86'; Machine = 0x014C; DestDir = $x86Out }
)

Step "Ensuring Rust targets (x64 + x86) are installed"
$installedTargetsList = (& rustup target list --installed)
if ($LASTEXITCODE) { throw "rustup target list --installed failed" }
$installedTargets = $installedTargetsList -join "`n"
foreach ($t in $targets) {
    if ($installedTargets -notmatch [regex]::Escape($t.Triple)) {
        Info "installing target $($t.Triple)…"
        Invoke-Native 'rustup' @('target', 'add', $t.Triple) | Out-Null
    }
}

# Pure PowerShell PE header + export table verifier (zero dumpbin/VS-shell dependency).
function Get-PeInfo([string]$DllPath) {
    $bytes = [System.IO.File]::ReadAllBytes($DllPath)
    if ($bytes.Length -lt 0x40 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) {
        throw "$DllPath is not a valid PE image (missing MZ header)"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 24) -gt $bytes.Length -or [BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) {
        throw "$DllPath is not a valid PE image (missing PE signature)"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    $numSections = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $optSize = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optStart = $peOffset + 24
    if ($optSize -lt 2 -or ($optStart + $optSize) -gt $bytes.Length) {
        throw "$DllPath has a truncated PE optional header"
    }
    $magic = [BitConverter]::ToUInt16($bytes, $optStart)
    # PE32 (0x10B): NumberOfRvaAndSizes at +92, export dir RVA at +96; PE32+ (0x20B): +108 / +112.
    if ($magic -eq 0x20B) {
        $numRvaOff = $optStart + 108
        $exportDirOffset = $optStart + 112
    } elseif ($magic -eq 0x10B) {
        $numRvaOff = $optStart + 92
        $exportDirOffset = $optStart + 96
    } else {
        throw "Unknown PE optional magic 0x$($magic.ToString('X'))"
    }
    if (($exportDirOffset + 8) -gt ($optStart + $optSize) -or ($exportDirOffset + 8) -gt $bytes.Length) {
        throw "$DllPath PE optional header is too short for export directory"
    }
    $exportRva = if ([BitConverter]::ToUInt32($bytes, $numRvaOff) -ge 1) {
        [BitConverter]::ToUInt32($bytes, $exportDirOffset)
    } else { 0 }

    $sections = @()
    $secStart = $optStart + $optSize
    if (($secStart + ($numSections * 40)) -gt $bytes.Length) {
        throw "$DllPath has truncated PE section headers"
    }
    for ($i = 0; $i -lt $numSections; $i++) {
        $off = $secStart + ($i * 40)
        $sections += [PSCustomObject]@{
            VirtualSize = [BitConverter]::ToUInt32($bytes, $off + 8)
            VirtualAddr = [BitConverter]::ToUInt32($bytes, $off + 12)
            RawSize     = [BitConverter]::ToUInt32($bytes, $off + 16)
            RawPtr      = [BitConverter]::ToUInt32($bytes, $off + 20)
        }
    }

    function RvaToFileOffset([uint32]$rva) {
        foreach ($s in $sections) {
            if ($rva -ge $s.VirtualAddr -and ($rva - $s.VirtualAddr) -lt $s.RawSize) {
                $mapped = [int64]($rva - $s.VirtualAddr) + [int64]$s.RawPtr
                if ($mapped -ge 0 -and $mapped -lt $bytes.Length) { return [int]$mapped }
            }
        }
        throw "Could not map RVA 0x$($rva.ToString('X')) in $DllPath"
    }

    $exports = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($exportRva -ne 0) {
        $expOff = RvaToFileOffset $exportRva
        if (($expOff + 40) -gt $bytes.Length) { throw "$DllPath has truncated export directory" }
        $numNames = [BitConverter]::ToUInt32($bytes, $expOff + 24)
        $namesRva = [BitConverter]::ToUInt32($bytes, $expOff + 32)
        $namesOff = RvaToFileOffset $namesRva
        for ($i = 0; $i -lt $numNames; $i++) {
            $entryOff = $namesOff + ($i * 4)
            if ($entryOff -lt 0 -or ($entryOff + 4) -gt $bytes.Length) { throw "$DllPath has truncated export name table" }
            $nameRva = [BitConverter]::ToUInt32($bytes, $entryOff)
            $nameOff = RvaToFileOffset $nameRva
            $end = $nameOff
            while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) { $end++ }
            $sym = [System.Text.Encoding]::ASCII.GetString($bytes, $nameOff, $end - $nameOff)
            [void]$exports.Add($sym)
        }
    }
    return [PSCustomObject]@{ Machine = $machine; Exports = $exports }
}

$requiredExports = @('polyg2p_create', 'polyg2p_phonemize', 'polyg2p_free_string', 'polyg2p_destroy')
$sizeMap = @{}

# ------------------------------------------------------------------ build & verify
foreach ($t in $targets) {
    Step "Building polyg2p.dll ($($t.Arch) / $($t.Triple))"
    Invoke-Native 'cargo' @(
        'build',
        '--manifest-path', $tomlPath,
        '--release',
        '--locked',
        '--target', $t.Triple,
        '--target-dir', $targetDir
    ) | Out-Null

    $builtDll = Join-Path $targetDir "$($t.Triple)\release\polyg2p.dll"
    if (-not (Test-Path -LiteralPath $builtDll)) {
        throw "cargo build did not produce $builtDll"
    }

    $info = Get-PeInfo $builtDll
    if ($info.Machine -ne $t.Machine) {
        throw ("{0} is PE machine 0x{1:X4}, expected 0x{2:X4}" -f $builtDll, $info.Machine, $t.Machine)
    }
    foreach ($sym in $requiredExports) {
        if (-not $info.Exports.Contains($sym)) {
            throw "Required C-ABI export '$sym' is missing from $builtDll"
        }
    }

    $len = (Get-Item -LiteralPath $builtDll).Length
    if ($len -gt $MaxBytesPerDll) {
        throw ("{0} is {1:N2} MiB, over the 4 MiB budget" -f $builtDll, ($len / 1MB))
    }

    New-Item -ItemType Directory -Path $t.DestDir -Force | Out-Null
    Copy-Item -LiteralPath $builtDll -Destination (Join-Path $t.DestDir 'polyg2p.dll') -Force
    $sizeMap[$t.Arch] = $len
    Info ("{0}\polyg2p.dll: machine 0x{1:X4}, {2:N2} MiB, all 4 C-ABI exports verified" -f $t.Arch, $info.Machine, ($len / 1MB))
}

# ------------------------------------------------------------------ behavioural probe (64-bit host)
if ([Environment]::Is64BitProcess) {
    Step "Running live C-ABI behavioural probe on x64\polyg2p.dll"
    $x64DllPath = Join-Path $x64Out 'polyg2p.dll'
    if (-not ([System.Management.Automation.PSTypeName]'Polyg2pBuildProbe').Type) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class Polyg2pBuildProbe
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string path);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr h, string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateFn(IntPtr dataDir);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr PhonemizeFn(IntPtr handle, byte[] text, byte[] lang);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeFn(IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestroyFn(IntPtr handle);

    private static string PtrToUtf8(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "";
        int len = 0;
        while (Marshal.ReadByte(ptr, len) != 0) len++;
        if (len == 0) return "";
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }

    public static void Verify(string dllPath)
    {
        IntPtr lib = LoadLibrary(dllPath);
        if (lib == IntPtr.Zero) throw new InvalidOperationException("LoadLibrary failed: " + Marshal.GetLastWin32Error());
        try
        {
            CreateFn create = (CreateFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(lib, "polyg2p_create"), typeof(CreateFn));
            PhonemizeFn phonemize = (PhonemizeFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(lib, "polyg2p_phonemize"), typeof(PhonemizeFn));
            FreeFn freeStr = (FreeFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(lib, "polyg2p_free_string"), typeof(FreeFn));
            DestroyFn destroy = (DestroyFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(lib, "polyg2p_destroy"), typeof(DestroyFn));

            IntPtr h = create(IntPtr.Zero);
            if (h == IntPtr.Zero) throw new InvalidOperationException("polyg2p_create(NULL) returned NULL");
            try
            {
                string[][] cases = new string[][]
                {
                    new string[] { "en", "Hello world." },
                    new string[] { "es", "Hola mundo." },
                    new string[] { "de", "Guten Tag." },
                    new string[] { "it", "Ciao mondo." },
                    new string[] { "ru", "\u041F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440." },
                };
                for (int i = 0; i < cases.Length; i++)
                {
                    string lang = cases[i][0];
                    string text = cases[i][1];
                    byte[] tb = Encoding.UTF8.GetBytes(text + "\0");
                    byte[] lb = Encoding.UTF8.GetBytes(lang + "\0");
                    IntPtr res = phonemize(h, tb, lb);
                    if (res == IntPtr.Zero) throw new InvalidOperationException("polyg2p_phonemize returned NULL for " + lang);
                    string ipa = PtrToUtf8(res);
                    freeStr(res);
                    if (string.IsNullOrWhiteSpace(ipa)) throw new InvalidOperationException("empty IPA for " + lang);
                }
                if (phonemize(h, Encoding.UTF8.GetBytes("test\0"), Encoding.UTF8.GetBytes("xx\0")) != IntPtr.Zero)
                    throw new InvalidOperationException("expected NULL for unknown lang");
                if (phonemize(IntPtr.Zero, Encoding.UTF8.GetBytes("test\0"), Encoding.UTF8.GetBytes("en\0")) != IntPtr.Zero)
                    throw new InvalidOperationException("expected NULL for null handle");
                freeStr(IntPtr.Zero);
            }
            finally
            {
                destroy(h);
                destroy(IntPtr.Zero);
            }
        }
        finally
        {
            FreeLibrary(lib);
        }
    }
}
"@
    }
    [Polyg2pBuildProbe]::Verify($x64DllPath)
    Info "live C-ABI probe passed (en, es, de, it, ru + null/unknown guards)"
}

# ------------------------------------------------------------------ LICENSE-POLYG2P.txt & BUILD-INFO
$noticeText = Get-Content -Raw -LiteralPath (Join-Path $srcDir 'NOTICE')
$licenseText = Get-Content -Raw -LiteralPath (Join-Path $srcDir 'LICENSE')
$rustcVerRaw = (& rustc --version)
if ($LASTEXITCODE) { throw "rustc --version failed" }
$rustcVer = "$rustcVerRaw".Trim()

@"
polyg2p — Apache License 2.0
============================

This archive INCLUDES polyg2p.dll (in engine\x64\ and engine\x86\). It is a
stripped Rust C-ABI wrapper (build/polyg2p-ffi/) around maxmelichov/polyg2p,
used by the optional BlueTTS V3 engine for English, Spanish, German, Italian,
and Russian G2P. It contains NO eSpeak NG or GPL code or data, and NO CC-BY-SA
lexicons (de.lex and it.lex are excluded; optional Apache-2.0/BSD/MIT data files
under polyg2p_data_nolex/ are downloaded on demand with BlueTTS weights).

  commit    $fullSha
  source    https://github.com/maxmelichov/polyg2p/tree/$fullSha
  wrapper   build/polyg2p-ffi/ in VibeSuperTonic
  terms     Apache License, Version 2.0 (see full text below)

-------------------------------------------------------------------------------
UPSTREAM NOTICE (maxmelichov/polyg2p @ $fullSha)
-------------------------------------------------------------------------------
$noticeText

-------------------------------------------------------------------------------
UPSTREAM LICENSE (Apache License, Version 2.0)
-------------------------------------------------------------------------------
$licenseText
"@ | Out-File -LiteralPath (Join-Path $OutDir 'LICENSE-POLYG2P.txt') -Encoding utf8

@"
polyg2p, built for VibeSuperTonic by build/build-polyg2p.ps1
commit      $fullSha
pin         $Pin
x64_bytes   $($sizeMap['x64'])
x86_bytes   $($sizeMap['x86'])
rustc       $rustcVer
profile     opt-level=z lto=true codegen-units=1 panic=unwind strip=true
source      https://github.com/maxmelichov/polyg2p/tree/$fullSha
licence     Apache-2.0 — see LICENSE-POLYG2P.txt beside this file
"@ | Out-File -LiteralPath (Join-Path $OutDir 'BUILD-INFO') -Encoding utf8

Step "Done"
Info "output   $OutDir"
Info "x64      $([math]::Round($sizeMap['x64']/1MB, 2)) MiB"
Info "x86      $([math]::Round($sizeMap['x86']/1MB, 2)) MiB"
