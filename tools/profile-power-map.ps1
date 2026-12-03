#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Measures what each HP firmware profile really enforces: EC values and the SMU's live limits.

.DESCRIPTION
    For each WMI thermal profile (Performance 0, Recommended 1, Cool 2, Quiet 3) it switches profile,
    waits for the firmware to settle, then records the EC's profile bytes (0x0A-0x0D, 0x29) and the SMU
    PM table (STAPM / fast / slow / Tctl / skin limits and current package power).
    Sends no SMU commands; only the profile is changed, and the original one is restored at the end.

    Run on a preset profile with no custom SMU limits active, ideally right after a restart: custom
    Tctl in particular is never reset by the firmware and would show up in every row.

.EXAMPLE
    .\profile-power-map.ps1
    .\profile-power-map.ps1 -SettleSeconds 15
#>
param(
    [ValidateRange(3, 60)][int]$SettleSeconds = 10
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'smu-common.ps1')   # also loads ec-common.ps1

$Names = @('Performance', 'Recommended', 'Cool', 'Quiet')

# HP BIOS WMI call (hpqBIOSInt4, "SECU" signature, feature 0x4C)
function Invoke-HpBiosInt4([uint32]$Command, [byte[]]$Payload) {
    $instance = Get-CimInstance -Namespace 'root\wmi' -ClassName 'hpqBIntM'
    $inData = New-CimInstance -ClassName 'hpqBDataIn' -Namespace 'root\wmi' -ClientOnly -Property @{
        Sign = [Text.Encoding]::ASCII.GetBytes('SECU'); Command = $Command; CommandType = [uint32]0x4C
        Size = [uint32]4; hpqBData = $Payload
    }
    (Invoke-CimMethod -InputObject $instance -MethodName 'hpqBIOSInt4' -Arguments @{ InData = $inData }).OutData
}

function Read-ECRequired([byte]$addr) {
    for ($i = 0; $i -lt 10; $i++) {
        $v = Read-ECByte $addr
        if ($null -ne $v) { return $v }
        Start-Sleep -Milliseconds 200
    }
    $null
}

$battery = Get-CimInstance Win32_Battery | Select-Object -First 1
$onAc = $battery.BatteryStatus -eq 2 -or ((Get-CimInstance -Namespace root/wmi -ClassName BatteryStatus -ErrorAction SilentlyContinue | Select-Object -First 1).PowerOnline)
$source = if ($onAc) { 'AC' } else { 'battery' }
Write-Host ("Power source: {0}, battery {1}%" -f $source, $battery.EstimatedChargeRemaining) -ForegroundColor Cyan

$original = $null
try {
    Open-EC
    Open-Smu
    $original = [int](Invoke-HpBiosInt4 1 @(0, 0, 0, 0)).Data[0]
    Write-Host "Original profile: $($Names[$original]) ($original)`n"

    $rows = foreach ($v in 0..3) {
        Write-Host "Switching to $($Names[$v]), settling $SettleSeconds s..."
        $rc = [int](Invoke-HpBiosInt4 2 @([byte]$v, 0, 0, 0)).rwReturnCode
        if ($rc -ne 0) { Write-Host "  rejected (rc $rc)" -ForegroundColor Yellow; continue }
        Start-Sleep -Seconds $SettleSeconds
        $pm = Get-PmTable
        [PSCustomObject]@{
            Profile        = $Names[$v]
            'EC 0x29'      = Read-ECRequired 0x29
            'EC MINL/FPPT/SPPT' = '{0}/{1}/{2}' -f (Read-ECRequired 0x0A), (Read-ECRequired 0x0B), (Read-ECRequired 0x0C)
            'EC skin'      = Read-ECRequired 0x0D
            'SMU STAPM'    = $pm['STAPM limit (W)']
            'SMU slow'     = $pm['Slow PPT limit (W)']
            'SMU fast'     = $pm['Fast PPT limit (W)']
            'SMU Tctl'     = $pm['Tctl limit (C)']
            'SMU skin'     = $pm['APU skin temp limit (C)']
            'Package now'  = $pm['Fast PPT value (W)']
        }
    }
    $rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

    $log = Join-Path $PSScriptRoot ('logs\profile-power-{0}-{1:yyyyMMdd-HHmmss}.csv' -f $source, (Get-Date))
    New-Item -ItemType Directory -Force (Split-Path -Parent $log) | Out-Null
    $rows | Export-Csv -LiteralPath $log -NoTypeInformation
    Write-Host "Saved: $log" -ForegroundColor Cyan
}
finally {
    if ($null -ne $original) {
        $rc = [int](Invoke-HpBiosInt4 2 @([byte]$original, 0, 0, 0)).rwReturnCode
        Write-Host $(if ($rc -eq 0) { "Restored profile $($Names[$original])." } else { "Restoring profile returned rc $rc" }) -ForegroundColor Cyan
    }
    Close-Smu
    Close-EC
}
