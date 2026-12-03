# Dumps every ACPI table the BIOS exposes to Windows into .\acpi\
# Uses the Win32 GetSystemFirmwareTable API, so no driver or external tool is needed.
# Usage: .\dump-acpi.ps1

$ErrorActionPreference = 'Stop'

Add-Type -Namespace Native -Name Fw -MemberDefinition @'
[DllImport("kernel32.dll", SetLastError = true)]
public static extern uint EnumSystemFirmwareTables(uint provider, byte[] buffer, uint size);
[DllImport("kernel32.dll", SetLastError = true)]
public static extern uint GetSystemFirmwareTable(uint provider, uint tableId, byte[] buffer, uint size);
'@

# Provider and table IDs are 4-char ASCII signatures packed into a uint, first char in the high byte
function ConvertTo-Sig([string]$s) {
    $b = [Text.Encoding]::ASCII.GetBytes($s); [Array]::Reverse($b); [BitConverter]::ToUInt32($b, 0)
}
$ACPI = ConvertTo-Sig 'ACPI'

$outDir = Join-Path $PSScriptRoot 'acpi'
New-Item -ItemType Directory -Force $outDir | Out-Null

# The table list is a flat array of 4-byte IDs, stored little-endian (i.e. as readable text)
$size = [Native.Fw]::EnumSystemFirmwareTables($ACPI, $null, 0)
$ids = New-Object byte[] $size
[void][Native.Fw]::EnumSystemFirmwareTables($ACPI, $ids, $size)

# The DSDT is linked from the FACP rather than the XSDT, so it is never enumerated; request it by name
$sigs = for ($i = 0; $i -lt $size; $i += 4) { [Text.Encoding]::ASCII.GetString($ids, $i, 4) }
$sigs = @('DSDT') + $sigs

$seen = @{}
foreach ($sig in $sigs) {
    # Table IDs are the raw signature bytes read little-endian (the reverse of the provider ID packing)
    $id = [BitConverter]::ToUInt32([Text.Encoding]::ASCII.GetBytes($sig), 0)

    # Windows only returns the first instance of a repeated signature (e.g. several SSDTs)
    $seen[$sig]++
    if ($seen[$sig] -gt 1) { continue }
    # MSDM holds the OEM Windows product key; never write it to disk
    if ($sig -eq 'MSDM') { continue }

    $len = [Native.Fw]::GetSystemFirmwareTable($ACPI, $id, $null, 0)
    $buf = New-Object byte[] $len
    [void][Native.Fw]::GetSystemFirmwareTable($ACPI, $id, $buf, $len)

    $oem = [Text.Encoding]::ASCII.GetString($buf, 10, 6).Trim([char]0, ' ')
    $tbl = [Text.Encoding]::ASCII.GetString($buf, 16, 8).Trim([char]0, ' ')
    $path = Join-Path $outDir ("{0}.dat" -f $sig.ToLower())
    [IO.File]::WriteAllBytes($path, $buf)

    [PSCustomObject]@{ Sig = $sig; Bytes = $len; OEM = $oem; TableId = $tbl }
}

$dupes = $seen.GetEnumerator() | Where-Object Value -gt 1
foreach ($d in $dupes) { Write-Warning "$($d.Key) appears $($d.Value) times; only the first was saved" }
