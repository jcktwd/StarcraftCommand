using StarcraftCommand.Hardware;

namespace StarcraftCommand.Models;

/// <summary>Persisted to %ProgramData%\StarcraftCommand\settings.json.</summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 2;
    public int Version { get; set; } = CurrentVersion;

    public Guid ActiveProfileId { get; set; } = Defaults.Balanced;
    /// <summary>All profiles in display order: HP presets (content refreshed from code on load) and custom ones.</summary>
    public List<Profile> Profiles { get; set; } = [.. Defaults.Presets(), .. Defaults.CustomProfiles()];
    public List<FanCurve> FanCurves { get; set; } = Defaults.Curves();
    /// <summary>App-wide: a safety limit shouldn't vary by profile.</summary>
    public int FailsafeC { get; set; } = 90;

    /// <summary>HP-key switcher: how long the highlight waits after the last press/arrow before applying.</summary>
    public int SwitcherDelayMs { get; set; } = 1750;

    /// <summary>The user's own CPU settings, saved before a tuned profile first changes them.</summary>
    public PowerSnapshot? SavedPower { get; set; }

    /// <summary>Firmware-enforced limits keyed "Base/AC" or "Base/DC", learned while no custom limits are active.</summary>
    public Dictionary<string, FirmwareDefaults> LearnedDefaults { get; set; } = [];

    /// <summary>Profile to switch to when AC is plugged in or removed (off by default).</summary>
    public PowerSourceSwitching AutoSwitch { get; set; } = new();

    /// <summary>Lets the local MCP bridge switch profiles and set the fan override (reads are always allowed).</summary>
    public bool AllowAiControl { get; set; }

    public Profile ActiveProfile => Profiles.FirstOrDefault(p => p.Id == ActiveProfileId) ?? Profiles[0];
    public Profile? FindProfile(Guid id) => Profiles.FirstOrDefault(p => p.Id == id);
    public FanCurve? FindCurve(Guid? id) => FanCurves.FirstOrDefault(c => c.Id == id);

    public static string DefaultsKey(FirmwareBase b, bool onAc) => $"{b}/{(onAc ? "AC" : "DC")}";
}
