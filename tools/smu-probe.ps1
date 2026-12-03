#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Read-only check that PawnIO can reach the AMD SMU (RyzenSMU module), plus the live PM table.

.DESCRIPTION
    Calls only read-only functions: codename, SMU firmware version, PM table location. Sends no
    SMU commands and changes no settings.

    -PmTable also asks the SMU to refresh its power-management table (the same transfer-to-DRAM
    request HWiNFO / RyzenAdj / UXTU send continuously for monitoring) and prints the live limits and values.

.EXAMPLE
    .\smu-probe.ps1
    .\smu-probe.ps1 -PmTable
#>
param(
    [switch]$PmTable
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'smu-common.ps1')

try {
    Open-Smu
    $info = Get-SmuInfo
    Write-Host ('CPU codename {0} (1 = Renoir), SMU firmware {1}, PM table 0x{2:X}' -f $info.CodeName, $info.Firmware, $info.PmVersion) -ForegroundColor Cyan

    if ($PmTable) {
        Write-Host "`nPM table (live):" -ForegroundColor Cyan
        $i = 0
        foreach ($e in (Get-PmTable).GetEnumerator()) {
            '  0x{0:X2}  {1,-26} {2,8:N1}' -f ($i * 4), $e.Key, $e.Value
            $i++
        }
    }
}
finally {
    Close-Smu
}
