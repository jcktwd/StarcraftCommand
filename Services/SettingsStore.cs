using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using StarcraftCommand.Hardware;
using StarcraftCommand.Models;

namespace StarcraftCommand.Services;

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON in %ProgramData%\StarcraftCommand.</summary>
public static class SettingsStore
{
    private const long MaxSettingsBytes = 1_000_000;
    private const int MaxProfiles = 50;
    private const int MaxCurves = 50;
    private const int MaxCurvePoints = 16;
    private const int MaxLearnedEntries = 16;

    private static readonly string FilePath = Path.Combine(AppLog.Folder, "settings.json");
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly (string Folder, string Path)[] LegacyPaths =
    [
        (Path.Combine(LocalAppData, "StarcraftCommand"), Path.Combine(LocalAppData, "StarcraftCommand", "settings.json")),
        (Path.Combine(LocalAppData, "StarcraftControl"), Path.Combine(LocalAppData, "StarcraftControl", "settings.json")),
    ];

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        AppSettings settings;
        var migrated = false;
        try
        {
            var source = FilePath;
            var sourceFolder = AppLog.Folder;
            if (!File.Exists(FilePath))
            {
                foreach (var legacy in LegacyPaths)
                {
                    if (File.Exists(legacy.Path))
                    {
                        source = legacy.Path;
                        sourceFolder = legacy.Folder;
                        migrated = true;
                        break;
                    }
                }
            }

            if (!File.Exists(source) || AppLog.IsReparsePoint(sourceFolder) || AppLog.IsReparsePoint(source))
            {
                settings = new AppSettings();
                migrated = false;
            }
            else if (new FileInfo(source).Length > MaxSettingsBytes)
            {
                AppLog.Write($"Settings file exceeds {MaxSettingsBytes} bytes, using defaults");
                settings = new AppSettings();
                migrated = false;
            }
            else
            {
                var json = File.ReadAllText(source);
                settings = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
            }
        }
        catch (Exception e)
        {
            AppLog.Write($"Settings unreadable, using defaults: {e.Message}");
            settings = new AppSettings();
            migrated = false;
        }
        Normalize(settings);
        if (migrated)
        {
            AppLog.Write("Migrated settings into %ProgramData%\\StarcraftCommand");
            Save(settings);
        }
        return settings;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            if (!AppLog.EnsureSafeFolder() || AppLog.IsReparsePoint(FilePath))
            {
                AppLog.Write("Refused to save settings: target path is a reparse point");
                return;
            }
            var tmpPath = FilePath + ".tmp";
            if (AppLog.IsReparsePoint(tmpPath))
            {
                AppLog.Write("Refused to save settings: temp path is a reparse point");
                return;
            }
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(settings, Options));
            File.Move(tmpPath, FilePath, overwrite: true);
        }
        catch (Exception e)
        {
            AppLog.Write($"Saving settings failed: {e.Message}");
        }
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var trimmed = value.Trim();
        return trimmed.Length > maxLen ? trimmed[..maxLen] : trimmed;
    }

    /// <summary>
    /// Presets always take their content from code (only Visible and position are user state); missing
    /// profiles/curves are restored, dangling references repaired, and all numeric limits clamped so a
    /// tampered or corrupted settings.json can never disable thermal safety or crash hardware writes.
    /// </summary>
    internal static void Normalize(AppSettings s)
    {
        s.Profiles ??= [];
        s.FanCurves ??= [];
        s.LearnedDefaults ??= [];
        s.AutoSwitch ??= new PowerSourceSwitching();

        s.Profiles.RemoveAll(p => p is null);
        s.FanCurves.RemoveAll(c => c is null);
        if (s.Profiles.Count > MaxProfiles) s.Profiles.RemoveRange(MaxProfiles, s.Profiles.Count - MaxProfiles);
        if (s.FanCurves.Count > MaxCurves) s.FanCurves.RemoveRange(MaxCurves, s.FanCurves.Count - MaxCurves);

        s.FailsafeC = Math.Clamp(s.FailsafeC, 75, 95);
        s.SwitcherDelayMs = Math.Clamp(s.SwitcherDelayMs, 500, 5000);

        foreach (var p in s.Profiles) p.IsPreset = false;

        var presets = Defaults.Presets();
        for (var i = 0; i < presets.Count; i++)
        {
            var fresh = presets[i];
            var index = s.Profiles.FindIndex(p => p.Id == fresh.Id);
            if (index < 0) s.Profiles.Insert(Math.Min(i, s.Profiles.Count), fresh);
            else
            {
                fresh.Visible = s.Profiles[index].Visible;
                s.Profiles[index] = fresh;
            }
        }
        if (s.FanCurves.Count == 0) s.FanCurves = Defaults.Curves();
        foreach (var c in s.FanCurves)
        {
            c.Name = Truncate(c.Name, 64) is { Length: > 0 } cn ? cn : "Untitled";
            c.Points ??= [];
            c.Points.RemoveAll(pt => pt is null);
            if (c.Points.Count == 0) c.Points = Defaults.Curves()[0].Points;
            if (c.Points.Count > MaxCurvePoints) c.Points.RemoveRange(MaxCurvePoints, c.Points.Count - MaxCurvePoints);
            foreach (var pt in c.Points)
            {
                pt.TempC = Math.Clamp(pt.TempC, 35, 95);
                pt.Rpm = Math.Clamp(pt.Rpm, EcMap.MinRpm, EcMap.MaxRpm);
            }
        }
        var defaultDescriptions = Defaults.CustomProfiles().ToDictionary(p => p.Id, p => p.Description);
        foreach (var p in s.Profiles.Where(p => !p.IsPreset))
        {
            p.Name = Truncate(p.Name, 64) is { Length: > 0 } pn ? pn : "Untitled";
            var desc = Truncate(p.Description, 200);
            p.Description = desc.Length > 0 ? desc : defaultDescriptions.GetValueOrDefault(p.Id);
            if (!Enum.IsDefined(p.Base)) p.Base = FirmwareBase.Quiet;
            p.Power ??= new PowerSetting();
            p.Temp ??= new TempSetting();
            p.Cpu ??= new CpuOptions();
            p.Fan ??= new FanSetting();
            if (!Enum.IsDefined(p.Fan.Mode)) p.Fan.Mode = FanMode.Auto;

            var stapm = double.IsFinite(p.Power.StapmW) ? Math.Clamp(p.Power.StapmW, 3, 58) : 10;
            var slow = double.IsFinite(p.Power.SlowW) ? Math.Clamp(p.Power.SlowW, stapm, 58) : Math.Max(stapm, 12);
            var fast = double.IsFinite(p.Power.FastW) ? Math.Clamp(p.Power.FastW, slow, 58) : Math.Max(slow, 18);
            p.Power.StapmW = stapm;
            p.Power.SlowW = slow;
            p.Power.FastW = fast;

            p.Temp.TctlC = Math.Clamp(p.Temp.TctlC, 60, 100);
            p.Cpu.MaxMHz = Math.Clamp(p.Cpu.MaxMHz, 0, 5000);
            if (p.Cpu.Epp is int epp) p.Cpu.Epp = Math.Clamp(epp, 0, 100);
            p.Cpu.Cores = Math.Clamp(p.Cpu.Cores, 0, PowerPlan.CoreCount);
            p.Fan.FixedRpm = Math.Clamp(p.Fan.FixedRpm, EcMap.MinRpm, EcMap.MaxRpm);
        }
        foreach (var p in s.Profiles.Where(p => p.Fan.Mode == FanMode.Curve && s.FindCurve(p.Fan.CurveId) is null))
            p.Fan.CurveId = s.FanCurves[0].Id;
        if (s.FindProfile(s.ActiveProfileId) is null) s.ActiveProfileId = Defaults.Balanced;
        // A deleted profile can't be an automatic target; fall back to "don't change"
        if (s.AutoSwitch.OnAc is Guid ac && s.FindProfile(ac) is null) s.AutoSwitch.OnAc = null;
        if (s.AutoSwitch.OnBattery is Guid dc && s.FindProfile(dc) is null) s.AutoSwitch.OnBattery = null;

        // Drop non-finite, out-of-range, or excess learned defaults so bad PM reads can't break saves or SMU writes
        var invalidKeys = s.LearnedDefaults
            .Where(kv => kv.Value is null ||
                         !double.IsFinite(kv.Value.StapmW) || kv.Value.StapmW is < 3 or > 58 ||
                         !double.IsFinite(kv.Value.SlowW) || kv.Value.SlowW is < 3 or > 58 ||
                         !double.IsFinite(kv.Value.FastW) || kv.Value.FastW is < 3 or > 58)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in invalidKeys) s.LearnedDefaults.Remove(k);
        if (s.LearnedDefaults.Count > MaxLearnedEntries)
        {
            foreach (var k in s.LearnedDefaults.Keys.Skip(MaxLearnedEntries).ToList())
                s.LearnedDefaults.Remove(k);
        }

        if (s.SavedPower is not null)
        {
            var valid = s.SavedPower.Values is { } saved &&
                Enum.GetValues<CpuSetting>().All(k =>
                    saved.TryGetValue(k, out var pair) && pair is { Length: 2 } &&
                    IsValidPowerValue(k, pair[0]) && IsValidPowerValue(k, pair[1]));
            if (!valid) s.SavedPower = null;
        }
        s.Version = AppSettings.CurrentVersion;
    }

    private static bool IsValidPowerValue(CpuSetting setting, uint value) => setting switch
    {
        CpuSetting.Boost => value <= 6,
        CpuSetting.Epp => value <= 100,
        CpuSetting.MaxFrequency => value <= 10000,
        CpuSetting.MinCores => value <= 100,
        CpuSetting.MaxCores => value <= 100,
        _ => false,
    };
}
