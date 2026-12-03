namespace StarcraftCommand.Models;

/// <summary>
/// Plain-language descriptions of profiles and fan settings, shared by the flyout and the editor. Technical
/// names (STAPM, PPT, Tctl, EC) stay in tooltips and Diagnostics.
/// </summary>
public static class ProfileText
{
    /// <summary>Short human-facing description: custom note if set, otherwise firmware/knob summary.</summary>
    public static string Describe(Profile p, AppSettings s, bool onAc)
    {
        if (p.IsPreset) return Firmware(p.Base, onAc);
        if (!string.IsNullOrWhiteSpace(p.Description)) return p.Description;
        return Technical(p, s, onAc);
    }

    /// <summary>Full tooltip combining the intent description and the underlying settings.</summary>
    public static string Tooltip(Profile p, AppSettings s, bool onAc)
    {
        if (p.IsPreset) return $"{p.Name}: {Firmware(p.Base, onAc)} ({Limits(Defaults.Firmware(p.Base, onAc))})";
        var tech = Technical(p, s, onAc);
        return !string.IsNullOrWhiteSpace(p.Description) ? $"{p.Name}: {p.Description}\n{tech}" : $"{p.Name}: {tech}";
    }

    /// <summary>Breakdown of the settings a custom profile changes.</summary>
    public static string Technical(Profile p, AppSettings s, bool onAc)
    {
        var parts = new List<string>
        {
            p.Base == FirmwareBase.Performance && !onAc ? "HP Performance (Balanced on battery)" : $"HP {p.Base}",
        };
        // The SMU allows 90 % of slow/fast; slow is what holds for minutes at a time
        if (p.Power.Custom) parts.Add($"{p.Power.SlowW * 0.9:0.#} W sustained, {p.Power.FastW * 0.9:0.#} W bursts");
        if (p.Temp.Custom) parts.Add($"CPU kept under {p.Temp.TctlC} °C");
        if (!p.Cpu.Boost) parts.Add("no turbo");
        if (p.Cpu.MaxMHz > 0) parts.Add($"max {p.Cpu.MaxMHz / 1000.0:0.0} GHz");
        if (p.Cpu.Epp is int epp) parts.Add(epp == 0 ? "max responsiveness" : $"power saving {epp}/100");
        if (p.Cpu.Cores > 0) parts.Add($"{p.Cpu.Cores} cores");
        parts.Add($"fan: {Fan(p.Fan, s)}");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// What an HP mode aims to do (with measured limits in the tooltip).
    /// </summary>
    public static string Firmware(FirmwareBase b, bool onAc) => b switch
    {
        FirmwareBase.Performance when !onAc => "Same as Balanced on battery — plug in for full Performance power.",
        FirmwareBase.Performance => "Fastest HP mode for heavy plugged-in workloads.",
        FirmwareBase.Balanced => "Everyday default — responsive bursts without loud fans.",
        FirmwareBase.Cool => "Keeps the chassis cool with an aggressive fan and lower power.",
        _ => "Low fan noise for light work — runs warmer because the fan stays slow.",
    };

    public static string Limits(FirmwareLimits f) =>
        $"about {Math.Min(f.StapmW, f.SlowW):0} W sustained, {f.FastW:0} W bursts, surface under {f.SkinC} °C";

    public static string Fan(FanSetting f, AppSettings s) => f.Mode switch
    {
        FanMode.Curve => $"{s.FindCurve(f.CurveId)?.Name ?? "custom"} curve",
        FanMode.Fixed => $"fixed {f.FixedRpm} RPM",
        FanMode.Max => "full speed",
        _ => "automatic",
    };
}
