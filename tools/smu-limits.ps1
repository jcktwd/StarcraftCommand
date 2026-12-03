#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Sets Renoir power / temperature limits through the SMU (MP1 mailbox) and verifies them in the PM table.

.DESCRIPTION
    Only STAPM, fast PPT, slow PPT and Tctl can be set (see $MP1_ALLOWED in smu-common.ps1).
    Omitted limits are left alone. Limits reset on reboot, and HP firmware may re-push its own
    on profile changes, AC plug/unplug or resume; -Show reports what is currently enforced.

    Order matters: the SMU expects fast >= slow >= STAPM, so limits are lowered STAPM-first
    and raised fast-first to keep every intermediate state valid.

.EXAMPLE
    .\smu-limits.ps1 -Show
    .\smu-limits.ps1 -StapmW 6 -SlowW 7 -FastW 8 -TctlC 70
#>
param(
    # 3 W floor: Renoir's uncore alone idles around 3-3.5 W, so lower limits can't actually be held
    [ValidateRange(3, 30)][double]$StapmW,
    [ValidateRange(3, 30)][double]$SlowW,
    [ValidateRange(3, 35)][double]$FastW,
    [ValidateRange(60, 95)][int]$TctlC,
    [switch]$Show
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'smu-common.ps1')

$LIMIT_ROWS = 'STAPM limit (W)', 'Fast PPT limit (W)', 'Slow PPT limit (W)', 'Tctl limit (C)'

function Show-Limits([string]$title) {
    $pm = Get-PmTable
    Write-Host $title -ForegroundColor Cyan
    foreach ($k in $LIMIT_ROWS + 'STAPM value (W)', 'Tctl value (C)', 'APU skin temp limit (C)', 'APU skin temp value (C)') {
        Write-Host ('  {0,-24} {1,6:N1}' -f $k, $pm[$k])
    }
    $pm
}

try {
    Open-Smu
    if ((Get-SmuInfo).CodeName -ne 1) { throw 'Not a Renoir CPU; the MP1 message IDs here are Renoir-specific.' }

    $before = Show-Limits 'Before:'
    if ($Show) { return }

    # Effective targets: anything not given stays as currently enforced
    $stapm = if ($PSBoundParameters.ContainsKey('StapmW')) { $StapmW } else { $before['STAPM limit (W)'] }
    $slow = if ($PSBoundParameters.ContainsKey('SlowW')) { $SlowW } else { $before['Slow PPT limit (W)'] }
    $fast = if ($PSBoundParameters.ContainsKey('FastW')) { $FastW } else { $before['Fast PPT limit (W)'] }
    if (-not ($fast -ge $slow -and $slow -ge $stapm)) {
        throw "Limits must satisfy fast >= slow >= STAPM (got fast $fast, slow $slow, STAPM $stapm)."
    }

    # Plain hashtable: on an [ordered] dictionary an integer index means position, not key
    $power = @{}
    if ($PSBoundParameters.ContainsKey('StapmW')) { $power[0x14] = $StapmW }
    if ($PSBoundParameters.ContainsKey('SlowW')) { $power[0x16] = $SlowW }
    if ($PSBoundParameters.ContainsKey('FastW')) { $power[0x15] = $FastW }
    # Lowering: STAPM, slow, fast. Raising: the reverse.
    $order = if ($fast -lt $before['Fast PPT limit (W)']) { 0x14, 0x16, 0x15 } else { 0x15, 0x16, 0x14 }

    Write-Host "`nSending:" -ForegroundColor Cyan
    foreach ($msg in $order) {
        if (-not $power.ContainsKey($msg)) { continue }
        $mw = [uint32][math]::Round($power[$msg] * 1000)
        $r = Send-Mp1Message $msg $mw
        '  0x{0:X2} {1,-16} {2,6} mW  -> {3}' -f $msg, $MP1_ALLOWED[$msg].Name, $mw, $r
    }
    if ($PSBoundParameters.ContainsKey('TctlC')) {
        $r = Send-Mp1Message 0x19 ([uint32]$TctlC)
        '  0x19 {0,-16} {1,6} C   -> {2}' -f $MP1_ALLOWED[0x19].Name, $TctlC, $r
    }

    Start-Sleep -Milliseconds 300
    Write-Host ''
    $after = Show-Limits 'After (read back from the PM table):'

    # Verify each requested limit landed (within 0.2 for float rounding)
    $want = @{}
    if ($PSBoundParameters.ContainsKey('StapmW')) { $want['STAPM limit (W)'] = $StapmW }
    if ($PSBoundParameters.ContainsKey('FastW')) { $want['Fast PPT limit (W)'] = $FastW }
    if ($PSBoundParameters.ContainsKey('SlowW')) { $want['Slow PPT limit (W)'] = $SlowW }
    if ($PSBoundParameters.ContainsKey('TctlC')) { $want['Tctl limit (C)'] = $TctlC }
    # The SMU scales fast/slow PPT requests (observed: 90 % on battery), so report the ratio rather than fail
    $bad = @()
    foreach ($k in $want.Keys) {
        $ratio = if ($want[$k] -ne 0) { $after[$k] / $want[$k] } else { 0 }
        if ([math]::Abs($after[$k] - $want[$k]) -le 0.2) { continue }
        if ($k -like '*PPT*' -and [math]::Abs($ratio - 0.9) -le 0.02) {
            Write-Host ('{0}: requested {1}, SMU enforces {2} (90 % PPT derate)' -f $k, $want[$k], $after[$k]) -ForegroundColor DarkYellow
            continue
        }
        $bad += '{0} (requested {1}, got {2})' -f $k, $want[$k], $after[$k]
    }
    if ($bad) { Write-Host ("Not applied as requested: {0}" -f ($bad -join '; ')) -ForegroundColor Yellow }
    else { Write-Host 'All requested limits verified in the PM table.' -ForegroundColor Green }
}
finally {
    Close-Smu
}
