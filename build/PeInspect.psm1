<#
.SYNOPSIS
    Pure PowerShell PE header and export-table inspector.
#>

function Get-PeInfo {
    param(
        [Parameter(Mandatory, Position = 0)]
        [Alias('DllPath')]
        [string]$Path
    )

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 0x40 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) {
        throw "$Path is not a valid PE image (missing MZ header)"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 24) -gt $bytes.Length -or [BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) {
        throw "$Path is not a valid PE image (missing PE signature)"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    $numSections = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $optSize = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optStart = $peOffset + 24
    if ($optSize -lt 2 -or ($optStart + $optSize) -gt $bytes.Length) {
        throw "$Path has a truncated PE optional header"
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
        throw "$Path PE optional header is too short for export directory"
    }
    $exportRva = if ([BitConverter]::ToUInt32($bytes, $numRvaOff) -ge 1) {
        [BitConverter]::ToUInt32($bytes, $exportDirOffset)
    } else { 0 }

    $sections = @()
    $secStart = $optStart + $optSize
    if (($secStart + ($numSections * 40)) -gt $bytes.Length) {
        throw "$Path has truncated PE section headers"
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
        throw "Could not map RVA 0x$($rva.ToString('X')) in $Path"
    }

    $exports = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($exportRva -ne 0) {
        $expOff = RvaToFileOffset $exportRva
        if (($expOff + 40) -gt $bytes.Length) { throw "$Path has truncated export directory" }
        $numNames = [BitConverter]::ToUInt32($bytes, $expOff + 24)
        $namesRva = [BitConverter]::ToUInt32($bytes, $expOff + 32)
        if ($numNames -gt 0) {
            $namesOff = RvaToFileOffset $namesRva
            for ($i = 0; $i -lt $numNames; $i++) {
                $entryOff = $namesOff + ($i * 4)
                if ($entryOff -lt 0 -or ($entryOff + 4) -gt $bytes.Length) { throw "$Path has truncated export name table" }
                $nameRva = [BitConverter]::ToUInt32($bytes, $entryOff)
                $nameOff = RvaToFileOffset $nameRva
                $end = $nameOff
                while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) { $end++ }
                $sym = [System.Text.Encoding]::ASCII.GetString($bytes, $nameOff, $end - $nameOff)
                [void]$exports.Add($sym)
            }
        }
    }
    return [PSCustomObject]@{ Machine = $machine; Exports = $exports }
}

Export-ModuleMember -Function Get-PeInfo
