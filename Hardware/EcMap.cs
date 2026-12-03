namespace StarcraftCommand.Hardware;

/// <summary>
/// Embedded Controller register map for HP StarcraftUMA (board 876E), from the DSDT and live testing.
/// Full evidence: docs\EC_MAP.md.
/// </summary>
internal static class EcMap
{
    public const string SupportedManufacturer = "HP";
    public const string SupportedBoard = "876E";

    public const byte Flags = 0x0F;       // bit 0 FANE (fan OK, never write), bit 3 FNSW (manual fan mode)
    public const int FnswBit = 3;
    public const byte Frpm = 0x11;        // fan RPM/100 in auto; echoes the target in manual mode
    public const byte Fnmx = 0x12;        // profile fan cap RPM/100 (57)
    public const byte Fwpm = 0x14;        // manual fan target RPM/100; 0xFF when not overridden
    public const byte Minl = 0x0A;        // profile sustained (STAPM) limit, W
    public const byte Fppt = 0x0B;        // profile fast PPT, W (SMU enforces 90 %)
    public const byte Sppt = 0x0C;        // profile slow PPT, W (SMU enforces 90 %)
    public const byte Sapu = 0x0D;        // profile skin-temperature (STT) limit, °C
    public const byte Profile = 0x29;     // active profile, same numbering as WMI 0x4C
    public const byte Ctmp = 0xB0;        // CPU temperature, °C

    public const byte FwpmIdle = 0xFF;
    public const byte MinTarget = 0x11;   // 1700 RPM: 900 stalls, 1300 lowest steady, plus margin
    public const byte MaxTarget = 0x3D;   // 6100 RPM: GTDC's 100 % constant; audibly above Cool mode's 5700

    public const int MinRpm = MinTarget * 100;
    public const int MaxRpm = MaxTarget * 100;
}
