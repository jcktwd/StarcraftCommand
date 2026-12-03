# Shared AMD SMU access over PawnIO (RyzenSMU module). Dot-source this file.
# Renoir only: MP1 mailbox addresses and message IDs below are from RyzenAdj / UXTU for FAM_RENOIR.
#
# The module's own ioctl_send_smu_command is wired to the RSMU mailbox (0x3B10A20), whose message IDs
# differ from MP1's, so power limits are sent to MP1 by hand through ioctl_read/write_smu_register,
# as UXTU does. Only the messages in $MP1_ALLOWED can be sent.

. (Join-Path $PSScriptRoot 'ec-common.ps1')   # PawnIO P/Invoke types only; the EC is not touched

$SmuModulePath = Join-Path $PSScriptRoot '..\Assets\PawnIO\RyzenSMU.bin'

# Renoir MP1 mailbox
$MP1_MSG = 0x3B10528
$MP1_RSP = 0x3B10564
$MP1_ARG = 0x3B10998

# SMU response codes
$SMU_RESPONSES = @{ 0x01 = 'OK'; 0xFF = 'FAILED'; 0xFE = 'UNKNOWN_CMD'; 0xFD = 'REJECTED_PREREQ'; 0xFC = 'REJECTED_BUSY' }

# MP1 messages this project may send (Renoir), with the unit of their argument.
# Plain hashtable: on an [ordered] dictionary an integer index means position, not key.
$MP1_ALLOWED = @{
    0x14 = @{ Name = 'STAPM limit'; Unit = 'mW' }
    0x15 = @{ Name = 'Fast PPT limit'; Unit = 'mW' }
    0x16 = @{ Name = 'Slow PPT limit'; Unit = 'mW' }
    0x19 = @{ Name = 'Tctl limit'; Unit = 'C' }
}

# First 26 floats of the Renoir PM table (version 0x370005), per RyzenAdj's offsets (verified against EC values)
$PM_LABELS = @(
    'STAPM limit (W)', 'STAPM value (W)', 'Fast PPT limit (W)', 'Fast PPT value (W)',
    'Slow PPT limit (W)', 'Slow PPT value (W)', 'APU slow limit (W)', 'APU slow value (W)',
    'TDC limit VDD (A)', 'TDC value VDD (A)', 'TDC limit SoC (A)', 'TDC value SoC (A)',
    'EDC limit VDD (A)', 'EDC value VDD (A)', 'EDC limit SoC (A)', 'EDC value SoC (A)',
    'Tctl limit (C)', 'Tctl value (C)', 'GFX temp limit (C)', 'GFX temp value (C)',
    'SoC temp limit (C)', 'SoC temp value (C)', 'APU skin temp limit (C)', 'APU skin temp value (C)',
    'dGPU skin temp limit (C)', 'dGPU skin temp value (C)'
)

$script:smu = [IntPtr]::Zero
$script:pciMutex = $null

function Invoke-SmuFn([string]$fn, [ulong[]]$in = @(), [int]$outCells = 0) {
    $out = [ulong[]]::new([Math]::Max($outCells, 1)); $n = [UIntPtr]::Zero
    $hr = [PawnIO.Native]::pawnio_execute($script:smu, $fn, $in, [UIntPtr]$in.Length, $out, [UIntPtr]$outCells, [ref]$n)
    [PSCustomObject]@{ Function = $fn; HRESULT = '0x{0:X8}' -f $hr; Ok = $hr -ge 0; Out = $out }
}

function Open-Smu {
    $h = [IntPtr]::Zero
    Assert-HResult ([PawnIO.Native]::pawnio_open([ref]$h)) 'pawnio_open'
    $script:smu = $h
    $blob = [IO.File]::ReadAllBytes($SmuModulePath)
    # The module checks the CPU at load time, so an unsupported CPU fails here
    Assert-HResult ([PawnIO.Native]::pawnio_load($h, $blob, [UIntPtr]$blob.Length)) 'pawnio_load (RyzenSMU)'
    # The module asks callers to hold this; UXTU and other SMU tools use the same name
    $script:pciMutex = New-Object Threading.Mutex($false, 'Global\Access_PCI')
}

function Close-Smu {
    if ($script:smu -ne [IntPtr]::Zero) { [void][PawnIO.Native]::pawnio_close($script:smu); $script:smu = [IntPtr]::Zero }
    if ($script:pciMutex) { $script:pciMutex.Dispose(); $script:pciMutex = $null }
}

function Get-SmuInfo {
    $code = Invoke-SmuFn 'ioctl_get_code_name' -outCells 1
    $ver = Invoke-SmuFn 'ioctl_get_smu_version' -outCells 1
    $pm = Invoke-SmuFn 'ioctl_resolve_pm_table' -outCells 2
    $v = [uint32]$ver.Out[0]
    [PSCustomObject]@{
        CodeName  = if ($code.Ok) { [int]$code.Out[0] } else { $null }   # 1 = Renoir in the module's enum
        Firmware  = if ($ver.Ok) { '{0}.{1}.{2}' -f (($v -shr 16) -band 0xFF), (($v -shr 8) -band 0xFF), ($v -band 0xFF) } else { $null }
        PmVersion = if ($pm.Ok) { [uint32]$pm.Out[0] } else { $null }
    }
}

# Returns an ordered map label -> value from the live PM table (Renoir 0x370005 only)
function Get-PmTable {
    if ((Get-SmuInfo).PmVersion -ne 0x370005) { throw 'PM table version is not 0x370005; labels would be wrong.' }
    $upd = Invoke-SmuFn 'ioctl_update_pm_table'
    if (-not $upd.Ok) { throw "ioctl_update_pm_table failed: $($upd.HRESULT)" }
    Start-Sleep -Milliseconds 100
    $tbl = Invoke-SmuFn 'ioctl_read_pm_table' -outCells ([Math]::Ceiling($PM_LABELS.Count / 2))
    if (-not $tbl.Ok) { throw "ioctl_read_pm_table failed: $($tbl.HRESULT)" }
    # Each 64-bit cell holds two little-endian float32s: low half = offset i*8, high half = i*8+4
    $floats = foreach ($q in $tbl.Out) {
        $b = [BitConverter]::GetBytes([uint64]$q)
        [BitConverter]::ToSingle($b, 0); [BitConverter]::ToSingle($b, 4)
    }
    $map = [ordered]@{}
    for ($i = 0; $i -lt $PM_LABELS.Count; $i++) { $map[$PM_LABELS[$i]] = [math]::Round($floats[$i], 1) }
    $map
}

function Read-SmuReg([uint32]$addr) {
    $r = Invoke-SmuFn 'ioctl_read_smu_register' @($addr) 1
    if (-not $r.Ok) { throw ('read_smu_register 0x{0:X} failed: {1}' -f $addr, $r.HRESULT) }
    [uint32]$r.Out[0]
}

function Write-SmuReg([uint32]$addr, [uint32]$value) {
    $r = Invoke-SmuFn 'ioctl_write_smu_register' @($addr, $value) 0
    if (-not $r.Ok) { throw ('write_smu_register 0x{0:X} failed: {1}' -f $addr, $r.HRESULT) }
}

# Polls the response register until the SMU posts a non-zero code (it is 0 while busy)
function Wait-Mp1Response([int]$timeoutMs = 500) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $rsp = Read-SmuReg $MP1_RSP
        if ($rsp -ne 0) { return $rsp }
    }
    0
}

# Sends one allowlisted MP1 message with a single argument; returns the response name ('OK' on success)
function Send-Mp1Message([int]$msg, [uint32]$arg) {
    if (-not $MP1_ALLOWED.ContainsKey($msg)) { throw ('MP1 message 0x{0:X2} is not in the allowlist' -f $msg) }
    if (-not $script:pciMutex.WaitOne(500)) { throw 'Access_PCI mutex busy' }
    try {
        if ((Wait-Mp1Response) -eq 0) { return 'TIMEOUT (SMU busy before send)' }
        Write-SmuReg $MP1_RSP 0
        # Six argument registers; only the first is used by the limit messages
        Write-SmuReg $MP1_ARG $arg
        for ($i = 1; $i -lt 6; $i++) { Write-SmuReg ($MP1_ARG + 4 * $i) 0 }
        Write-SmuReg $MP1_MSG $msg
        $rsp = Wait-Mp1Response
        if ($rsp -eq 0) { return 'TIMEOUT' }
        if ($SMU_RESPONSES.ContainsKey([int]$rsp)) { $SMU_RESPONSES[[int]$rsp] } else { '0x{0:X2}' -f $rsp }
    } finally { $script:pciMutex.ReleaseMutex() }
}
