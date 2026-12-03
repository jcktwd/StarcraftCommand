using StarcraftCommand.Hardware;

namespace StarcraftCommand.Models;

/// <summary>One 1-second sample of everything the flyout shows.</summary>
public sealed record Telemetry
{
    public DateTime Time { get; init; } = DateTime.Now;
    public int? CpuC { get; init; }            // EC CTMP
    public int? FanRpm { get; init; }          // EC FRPM × 100 (the target while manual)
    public bool FanManual { get; init; }       // EC FNSW
    public int? FanTargetRpm { get; init; }    // what the app is driving, when manual
    public int? HpMode { get; init; }          // EC 0x29
    public PmTable? Pm { get; init; }
    public bool OnAc { get; init; }
    public Guid ProfileId { get; init; }
    public FanSetting? FanOverride { get; init; }
    public bool SmuDrift { get; init; }        // the active profile's custom limits were overwritten
    public bool AutoSwitchPaused { get; init; } // a manual choice holds until the power source changes
    public bool FailsafeActive { get; init; }
    public bool FanControlRunning { get; init; }
    public string? EcError { get; init; }
    public string? SmuError { get; init; }
}
