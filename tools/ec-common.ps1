# Shared ACPI Embedded Controller access over PawnIO (LpcACPIEC module). Dot-source this file.
# Protocol: ports 0x62 (data) / 0x66 (command/status). Offsets and meanings are in docs/EC_MAP.md.
#
# Writes are refused unless the caller opts in with Enable-ECWrite, which takes an allowlist of
# address -> mask of bits that may change. Any write touching other addresses or bits throws.

$PawnIOLib = 'C:\Program Files\PawnIO\PawnIOLib.dll'
$ModulePath = Join-Path $PSScriptRoot '..\Assets\PawnIO\LpcACPIEC.bin'

Add-Type -Namespace PawnIO -Name Native -MemberDefinition @"
[DllImport(@"$PawnIOLib", CharSet = CharSet.Ansi)]
public static extern int pawnio_open(out IntPtr handle);
[DllImport(@"$PawnIOLib")]
public static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);
[DllImport(@"$PawnIOLib", CharSet = CharSet.Ansi)]
public static extern int pawnio_execute(IntPtr handle, string name, ulong[] input, UIntPtr inSize, ulong[] output, UIntPtr outSize, out UIntPtr returned);
[DllImport(@"$PawnIOLib")]
public static extern int pawnio_close(IntPtr handle);
"@

# --- ACPI EC protocol constants ---
$EC_DATA = 0x62
$EC_SC   = 0x66          # status (read) / command (write)
$OBF     = 0x01          # status bit 0: output buffer full, a byte is waiting for us at 0x62
$IBF     = 0x02          # status bit 1: input buffer full, EC hasn't consumed our last byte yet
$RD_EC   = 0x80
$WR_EC   = 0x81

$script:pio = [IntPtr]::Zero
$script:ecMutex = $null
$script:ecWriteMasks = @{}   # empty = read-only

function Assert-HResult([int]$hr, [string]$what) {
    if ($hr -lt 0) { throw ('{0} failed: HRESULT 0x{1:X8}' -f $what, $hr) }
}

function Open-EC {
    $h = [IntPtr]::Zero
    Assert-HResult ([PawnIO.Native]::pawnio_open([ref]$h)) 'pawnio_open'
    $script:pio = $h
    $blob = [IO.File]::ReadAllBytes($ModulePath)
    Assert-HResult ([PawnIO.Native]::pawnio_load($h, $blob, [UIntPtr]$blob.Length)) 'pawnio_load (LpcACPIEC)'
    # Shared lock used by LibreHardwareMonitor, FanControl, NBFC etc. so EC tools don't interleave transactions.
    # Windows' own ACPI EC driver does not take it, hence the retry/verify logic in Read-ECByte.
    $script:ecMutex = New-Object Threading.Mutex($false, 'Global\Access_EC')
}

function Close-EC {
    if ($script:pio -ne [IntPtr]::Zero) { [void][PawnIO.Native]::pawnio_close($script:pio); $script:pio = [IntPtr]::Zero }
    if ($script:ecMutex) { $script:ecMutex.Dispose(); $script:ecMutex = $null }
    $script:ecWriteMasks = @{}
}

function Read-Port([int]$port) {
    $out = [ulong[]]::new(1); $n = [UIntPtr]::Zero
    Assert-HResult ([PawnIO.Native]::pawnio_execute($script:pio, 'ioctl_pio_read', [ulong[]]@($port), [UIntPtr]1, $out, [UIntPtr]1, [ref]$n)) "pio_read 0x$('{0:X2}' -f $port)"
    [byte]$out[0]
}

function Write-Port([int]$port, [int]$value) {
    if ($port -eq $EC_SC) {
        $allowed = if ($script:ecWriteMasks.Count) { $RD_EC, $WR_EC } else { , $RD_EC }
        if ($value -notin $allowed) { throw ('Refusing EC command 0x{0:X2} (writes not enabled)' -f $value) }
    }
    $out = [ulong[]]::new(1); $n = [UIntPtr]::Zero
    Assert-HResult ([PawnIO.Native]::pawnio_execute($script:pio, 'ioctl_pio_write', [ulong[]]@($port, $value), [UIntPtr]2, $out, [UIntPtr]0, [ref]$n)) "pio_write 0x$('{0:X2}' -f $port)"
}

function Wait-Status([int]$mask, [bool]$set, [int]$timeoutMs = 50) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        if ([bool]((Read-Port $EC_SC) -band $mask) -eq $set) { return $true }
    }
    $false
}

# Failure tallies, keyed by the handshake stage that timed out, plus reads where retries never agreed
$script:stats = [ordered]@{ ok = 0; 'timeout:IBF-before-cmd' = 0; 'timeout:IBF-after-cmd' = 0; 'timeout:OBF' = 0; disagree = 0; 'gave-up' = 0; 'mutex-busy' = 0 }
$script:lastFail = $null

# One EC READ transaction: wait IBF=0, cmd 0x80, wait IBF=0, address, wait OBF=1, read data
function Read-ECByteOnce([byte]$addr) {
    $script:lastFail = $null
    if (-not (Wait-Status $IBF $false)) { $script:lastFail = 'timeout:IBF-before-cmd'; return $null }
    Write-Port $EC_SC $RD_EC
    if (-not (Wait-Status $IBF $false)) { $script:lastFail = 'timeout:IBF-after-cmd'; return $null }
    Write-Port $EC_DATA $addr
    # Good reads complete in <3 ms; a lost response (likely consumed by Windows' GPE-driven EC driver) never arrives
    if (-not (Wait-Status $OBF $true 10)) { $script:lastFail = 'timeout:OBF'; return $null }
    Read-Port $EC_DATA
}

# Returns the first value seen twice across up to 8 transactions; timeouts in between are skipped, not reset
function Read-ECByte([byte]$addr) {
    if (-not $script:ecMutex.WaitOne(200)) { $script:stats['mutex-busy']++; return $null }
    try {
        $seen = @{}
        for ($try = 0; $try -lt 8; $try++) {
            $v = Read-ECByteOnce $addr
            if ($null -eq $v) { $script:stats[$script:lastFail]++; continue }
            if ($seen.ContainsKey($v)) { $script:stats.ok++; return $v }
            $seen[$v] = $true
        }
        $script:stats[$(if ($seen.Count) { 'disagree' } else { 'gave-up' })]++
        $null
    } finally { $script:ecMutex.ReleaseMutex() }
}

function Read-ECAll {
    $ram = [object[]]::new(256)
    for ($a = 0; $a -lt 256; $a++) { $ram[$a] = Read-ECByte $a }
    , $ram
}

function Format-Byte($v) { if ($null -eq $v) { '??' } else { '{0:X2}' -f $v } }

# --- Writing ---

# $Masks: hashtable of address -> bits allowed to change, e.g. @{ 0x14 = 0xFF; 0x0F = 0x08 }
function Enable-ECWrite([hashtable]$Masks) {
    $script:ecWriteMasks = @{}
    foreach ($k in $Masks.Keys) { $script:ecWriteMasks[[int]$k] = [int]$Masks[$k] }
}

# One EC WRITE transaction: wait IBF=0, cmd 0x81, wait IBF=0, address, wait IBF=0, data, wait IBF=0.
# No OBF phase, so the response-loss seen on reads cannot affect it.
function Write-ECByteOnce([byte]$addr, [byte]$value) {
    if (-not (Wait-Status $IBF $false)) { return $false }
    Write-Port $EC_SC $WR_EC
    if (-not (Wait-Status $IBF $false)) { return $false }
    Write-Port $EC_DATA $addr
    if (-not (Wait-Status $IBF $false)) { return $false }
    Write-Port $EC_DATA $value
    Wait-Status $IBF $false
}

# Writes $value to $addr after checking the allowlist mask against the current value, then verifies the masked bits.
function Write-ECByte([byte]$addr, [byte]$value) {
    if (-not $script:ecWriteMasks.ContainsKey([int]$addr)) { throw ('EC 0x{0:X2} is not in the write allowlist' -f $addr) }
    $mask = $script:ecWriteMasks[[int]$addr]
    if (-not $script:ecMutex.WaitOne(500)) { throw 'Access_EC mutex busy' }
    try {
        $cur = Read-ECByte $addr
        if ($null -eq $cur) { throw ('Could not read EC 0x{0:X2} before writing' -f $addr) }
        if ((($cur -bxor $value) -band (-bnot $mask) -band 0xFF) -ne 0) {
            throw ('Write 0x{0:X2}->0x{1:X2} at EC 0x{2:X2} would change bits outside mask 0x{3:X2}' -f $cur, $value, $addr, $mask)
        }
        for ($try = 0; $try -lt 3; $try++) {
            if (Write-ECByteOnce $addr $value) {
                $back = Read-ECByte $addr
                if ($null -ne $back -and (($back -bxor $value) -band $mask) -eq 0) { return $true }
            }
        }
        $false
    } finally { $script:ecMutex.ReleaseMutex() }
}

# Read-modify-write of one bit, leaving every other bit as the EC currently has it
function Set-ECBit([byte]$addr, [int]$bit, [bool]$on) {
    $cur = Read-ECByte $addr
    if ($null -eq $cur) { throw ('Could not read EC 0x{0:X2}' -f $addr) }
    $new = if ($on) { $cur -bor (1 -shl $bit) } else { $cur -band (-bnot (1 -shl $bit)) -band 0xFF }
    Write-ECByte $addr ([byte]$new)
}
