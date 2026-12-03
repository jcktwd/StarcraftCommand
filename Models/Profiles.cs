namespace StarcraftCommand.Models;

/// <summary>HP firmware mode a profile builds on; the value is the WMI 0x4C / EC 0x29 number.</summary>
public enum FirmwareBase { Performance = 0, Balanced = 1, Cool = 2, Quiet = 3 }

public enum FanMode { Auto, Curve, Fixed, Max }

public sealed class FanSetting
{
    public FanMode Mode { get; set; } = FanMode.Auto;
    public Guid? CurveId { get; set; }
    public int FixedRpm { get; set; } = 3000;
}

/// <summary>Custom SMU power limits in requested watts. The SMU enforces 90 % of slow/fast on this platform.</summary>
public sealed class PowerSetting
{
    public bool Custom { get; set; }
    public double StapmW { get; set; } = 10;
    public double SlowW { get; set; } = 12;
    public double FastW { get; set; } = 18;
}

public sealed class TempSetting
{
    public bool Custom { get; set; }
    public int TctlC { get; set; } = 85;
}

/// <summary>Windows power-plan CPU options. Defaults mean "leave the user's own settings alone".</summary>
public sealed class CpuOptions
{
    public bool Boost { get; set; } = true;
    /// <summary>0 = no cap. Renoir only has 2000/1700/1400 MHz P-states.</summary>
    public int MaxMHz { get; set; }
    /// <summary>Energy performance preference 0 (performance) .. 100 (efficiency); null = leave as is.</summary>
    public int? Epp { get; set; }
    /// <summary>Cores left unparked; 0 = all.</summary>
    public int Cores { get; set; }

    public bool IsTuned => !Boost || MaxMHz > 0 || Epp is not null || Cores > 0;
}

public sealed class Profile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New profile";
    public string? Description { get; set; }
    public string Icon { get; set; } = "Star24";
    public bool IsPreset { get; set; }
    public bool Visible { get; set; } = true;
    public FirmwareBase Base { get; set; } = FirmwareBase.Quiet;
    public PowerSetting Power { get; set; } = new();
    public TempSetting Temp { get; set; } = new();
    public CpuOptions Cpu { get; set; } = new();
    public FanSetting Fan { get; set; } = new();

    public bool UsesSmu => Power.Custom || Temp.Custom;
}

public sealed class CurvePoint
{
    public int TempC { get; set; }
    public int Rpm { get; set; }
}

public sealed class FanCurve
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New curve";
    public List<CurvePoint> Points { get; set; } = [];
}

/// <summary>
/// Limits the firmware enforces for one base mode and power source, learned from the SMU PM table.
/// Tctl isn't learned: it's 100 °C in every HP mode, and profile switches never re-send it, so a value seen
/// here only ever reflected whatever an earlier tool left behind. (Older settings files still carry a TctlC;
/// the serializer ignores it and it drops out on the next save.)
/// </summary>
public sealed class FirmwareDefaults
{
    public double StapmW { get; set; }
    public double SlowW { get; set; }
    public double FastW { get; set; }
    public DateTime Learned { get; set; }
}

/// <summary>Measured enforced limits of an HP mode (STAPM wanders ±2 W: the firmware steers it by skin temperature).</summary>
public sealed record FirmwareLimits(double StapmW, double SlowW, double FastW, int SkinC);

/// <summary>Automatic profile switching when the power source changes. Null = leave the profile alone.</summary>
public sealed class PowerSourceSwitching
{
    public bool Enabled { get; set; }
    public Guid? OnAc { get; set; }
    public Guid? OnBattery { get; set; }

    public Guid? For(bool onAc) => onAc ? OnAc : OnBattery;
}

/// <summary>Built-in definitions: the four HP presets (fixed IDs, locked) and default custom profiles and curves.</summary>
public static class Defaults
{
    public static readonly Guid Performance = new("5c7a0000-0000-4000-8000-000000000000");
    public static readonly Guid Balanced = new("5c7a0000-0000-4000-8000-000000000001");
    public static readonly Guid Cool = new("5c7a0000-0000-4000-8000-000000000002");
    public static readonly Guid Quiet = new("5c7a0000-0000-4000-8000-000000000003");
    public static readonly Guid Silent = new("5c7a0000-0000-4000-8000-000000000010");
    public static readonly Guid Trickle = new("5c7a0000-0000-4000-8000-000000000011");
    public static readonly Guid Extreme = new("5c7a0000-0000-4000-8000-000000000012");
    public static readonly Guid Perf4Core = new("5c7a0000-0000-4000-8000-000000000013");
    public static readonly Guid DefaultCurve = new("5c7a0000-0000-4000-8000-000000000100");
    public static readonly Guid WhisperCurve = new("5c7a0000-0000-4000-8000-000000000101");
    public static readonly Guid AggressiveCurve = new("5c7a0000-0000-4000-8000-000000000102");

    public static readonly IReadOnlyList<string> Icons =
    [
        "Flash24", "Scales24", "WeatherSnowflake24", "SpeakerOff24", "LeafOne24", "BatterySaver24",
        "WeatherMoon24", "Sleep24", "Games24", "Headphones24", "Book24", "Code24",
        "Video24", "Airplane24", "Home24", "Briefcase24", "Fire24", "Rocket24",
        "Heart24", "Star24", "PeopleTeam24", "MusicNote224", "Beach24", "TopSpeed24",
    ];

    /// <summary>HP presets. Their content is always taken from here; only Visible and order are user state.</summary>
    public static IReadOnlyList<Profile> Presets() =>
    [
        // What each allows comes from Firmware() below, per power source (ProfileText.Firmware describes it)
        Preset(Performance, "Performance", "Flash24", FirmwareBase.Performance, "Fastest HP mode for heavy plugged-in workloads."),
        Preset(Balanced, "Balanced", "Scales24", FirmwareBase.Balanced, "Everyday default — responsive bursts without loud fans."),
        Preset(Cool, "Cool", "WeatherSnowflake24", FirmwareBase.Cool, "Keeps the chassis cool with an aggressive fan and lower power."),
        Preset(Quiet, "Quiet", "SpeakerOff24", FirmwareBase.Quiet, "Low fan noise for light work — runs warmer because the fan stays slow."),
    ];

    private static Profile Preset(Guid id, string name, string icon, FirmwareBase b, string description) =>
        new() { Id = id, Name = name, Description = description, Icon = icon, IsPreset = true, Base = b };

    /// <summary>The SMU's Tctl limit in every HP mode. HP profile switches never re-send it; only a reboot resets it.</summary>
    public const int FirmwareTctlC = 100;

    /// <summary>
    /// Enforced limits per HP mode and power source (fresh boot, profile-power-map.ps1, 2026-09-26). Used to
    /// restore the firmware's limits when none have been learned yet: the EC's copies (0x0A-0x0C) can lag more
    /// than 10 s behind a switch, so they may still describe the previous mode. Performance only raises its
    /// limits on AC; on battery the firmware gives it Balanced's.
    /// </summary>
    public static FirmwareLimits Firmware(FirmwareBase b, bool onAc) => b switch
    {
        FirmwareBase.Performance when onAc => new(30, 22.5, 27, 46),
        FirmwareBase.Performance => new(17, 19.8, 27, 40),
        FirmwareBase.Balanced => new(15, 19.8, 27, 40),
        FirmwareBase.Cool => new(8, 9, 13.5, 38),
        _ => new(10, 10.8, 16.2, 36),
    };

    public static IReadOnlyList<Profile> CustomProfiles() =>
    [
        new()
        {
            Id = Extreme, Name = "Extreme", Icon = "Fire24", Base = FirmwareBase.Performance,
            Description = "Unthrottled 40 W sustained / 50 W burst power and full fan for heavy loads.",
            // 40 W sustained (44.4 W * 0.9 = 40.0 W), 50 W bursts (55.6 W * 0.9 = 50.0 W)
            Power = new() { Custom = true, StapmW = 40, SlowW = 44.4, FastW = 55.6 },
            Temp = new() { Custom = true, TctlC = 100 },
            Cpu = new() { Boost = true, Epp = 0 },
            Fan = new() { Mode = FanMode.Max },
        },
        new()
        {
            Id = Perf4Core, Name = "Performance (4 Core)", Icon = "Flash24", Base = FirmwareBase.Performance,
            Description = "Focuses power and thermal headroom into 4 active cores for higher single-core boost.",
            Cpu = new() { Boost = true, Epp = 0, Cores = 4 },
        },
        new()
        {
            Id = Silent, Name = "SilentCool", Icon = "LeafOne24", Base = FirmwareBase.Quiet,
            Description = "Cool and near-silent — throttles the CPU (no turbo) so the fan barely needs to spin.",
            Cpu = new() { Boost = false, MaxMHz = 1700, Epp = 80 },
        },
        new()
        {
            Id = Trickle, Name = "Trickle", Icon = "BatterySaver24", Base = FirmwareBase.Quiet,
            Description = "Ultra-low 4 W draw to stretch battery life as far as possible.",
            // Slow/fast padded for the SMU's 90 %: 4.4 -> 4.0 W, 5.6 -> 5.0 W
            Power = new() { Custom = true, StapmW = 4, SlowW = 4.4, FastW = 5.6 },
            Cpu = new() { Boost = false, MaxMHz = 1400, Epp = 100 },
        },
    ];

    public static List<FanCurve> Curves() =>
    [
        new() { Id = DefaultCurve, Name = "Default", Points = Pts((50, 1700), (60, 2300), (70, 3200), (80, 4500), (88, 6100)) },
        new() { Id = WhisperCurve, Name = "Whisper", Points = Pts((55, 1700), (65, 2000), (75, 2800), (85, 4200), (90, 6100)) },
        new() { Id = AggressiveCurve, Name = "Aggressive", Points = Pts((45, 2000), (55, 3000), (65, 4200), (75, 5400), (82, 6100)) },
    ];

    private static List<CurvePoint> Pts(params (int T, int R)[] p) => p.Select(x => new CurvePoint { TempC = x.T, Rpm = x.R }).ToList();
}
