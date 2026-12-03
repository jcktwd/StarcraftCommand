using StarcraftCommand.Hardware;
using StarcraftCommand.Models;
using StarcraftCommand.Services;
using Xunit;

namespace StarcraftCommand.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void Normalize_ClampsOutOfRangeAndNonFiniteValues()
    {
        var customId = Guid.NewGuid();
        var settings = new AppSettings
        {
            FailsafeC = 200,
            SwitcherDelayMs = 10,
            Profiles =
            [
                new Profile
                {
                    Id = customId,
                    Name = "   ",
                    Base = (FirmwareBase)99,
                    Power = new PowerSetting { Custom = true, StapmW = double.NaN, SlowW = 1, FastW = 999 },
                    Temp = new TempSetting { Custom = true, TctlC = 150 },
                    Cpu = new CpuOptions { MaxMHz = 99999, Epp = -20, Cores = 999 },
                    Fan = new FanSetting { Mode = (FanMode)42, FixedRpm = 100 },
                },
            ],
            FanCurves =
            [
                new FanCurve
                {
                    Name = "",
                    Points = [new CurvePoint { TempC = 5, Rpm = 500 }, new CurvePoint { TempC = 120, Rpm = 9999 }],
                },
            ],
        };

        SettingsStore.Normalize(settings);

        Assert.Equal(95, settings.FailsafeC);
        Assert.Equal(500, settings.SwitcherDelayMs);

        var p = settings.FindProfile(customId)!;
        Assert.Equal("Untitled", p.Name);
        Assert.Equal(FirmwareBase.Quiet, p.Base);
        Assert.Equal(FanMode.Auto, p.Fan.Mode);
        Assert.Equal(10, p.Power.StapmW);
        Assert.Equal(10, p.Power.SlowW);
        Assert.Equal(58, p.Power.FastW);
        Assert.True(p.Power.FastW >= p.Power.SlowW && p.Power.SlowW >= p.Power.StapmW);
        Assert.Equal(100, p.Temp.TctlC);
        Assert.Equal(5000, p.Cpu.MaxMHz);
        Assert.Equal(0, p.Cpu.Epp);
        Assert.Equal(PowerPlan.CoreCount, p.Cpu.Cores);
        Assert.Equal(EcMap.MinRpm, p.Fan.FixedRpm);

        var pts = settings.FanCurves[0].Points;
        Assert.Equal(35, pts[0].TempC);
        Assert.Equal(EcMap.MinRpm, pts[0].Rpm);
        Assert.Equal(95, pts[1].TempC);
        Assert.Equal(EcMap.MaxRpm, pts[1].Rpm);
    }

    [Fact]
    public void Normalize_DoesNotResurrectDeletedCustomProfiles_ButRestoresPresets()
    {
        var settings = new AppSettings();
        settings.Profiles.RemoveAll(p => p.Id == Defaults.Extreme || p.Id == Defaults.Balanced);
        settings.ActiveProfileId = Defaults.Extreme;
        settings.AutoSwitch = new PowerSourceSwitching { Enabled = true, OnAc = Defaults.Extreme, OnBattery = Defaults.Balanced };

        SettingsStore.Normalize(settings);

        Assert.Null(settings.FindProfile(Defaults.Extreme));
        Assert.NotNull(settings.FindProfile(Defaults.Balanced));
        Assert.Equal(Defaults.Balanced, settings.ActiveProfileId);
        Assert.Null(settings.AutoSwitch.OnAc);
        Assert.Equal(Defaults.Balanced, settings.AutoSwitch.OnBattery);
    }

    [Fact]
    public void Normalize_DropsIncompleteSavedPowerSnapshot()
    {
        var settings = new AppSettings
        {
            SavedPower = new PowerSnapshot
            {
                Values = new Dictionary<CpuSetting, uint[]> { [CpuSetting.Boost] = [2] },
            },
        };

        SettingsStore.Normalize(settings);

        Assert.Null(settings.SavedPower);
    }

    [Fact]
    public void Normalize_DropsInvalidLearnedDefaultsAndOutOfRangeSavedPower()
    {
        var settings = new AppSettings
        {
            LearnedDefaults = new Dictionary<string, FirmwareDefaults>
            {
                ["Balanced/AC"] = new() { StapmW = 15, SlowW = 19.8, FastW = 27 },
                ["Bad/NaN"] = new() { StapmW = double.NaN, SlowW = 15, FastW = 25 },
                ["Bad/Range"] = new() { StapmW = 10, SlowW = 999, FastW = 25 },
            },
            SavedPower = new PowerSnapshot
            {
                Values = new Dictionary<CpuSetting, uint[]>
                {
                    [CpuSetting.Boost] = [2, 2],
                    [CpuSetting.Epp] = [250, 50], // out of 0..100 range
                    [CpuSetting.MaxFrequency] = [0, 0],
                    [CpuSetting.MinCores] = [100, 100],
                    [CpuSetting.MaxCores] = [100, 100],
                },
            },
        };

        SettingsStore.Normalize(settings);

        Assert.Single(settings.LearnedDefaults);
        Assert.True(settings.LearnedDefaults.ContainsKey("Balanced/AC"));
        Assert.Null(settings.SavedPower);
    }

    [Fact]
    public void Normalize_StripsNullCollectionEntriesAndNullSavedPowerValues()
    {
        var settings = new AppSettings
        {
            Profiles = [null!],
            FanCurves = [null!, new FanCurve { Name = "HasNullPt", Points = [null!, new CurvePoint { TempC = 60, Rpm = 2500 }] }],
            SavedPower = new PowerSnapshot { Values = null! },
        };

        SettingsStore.Normalize(settings);

        Assert.DoesNotContain(settings.Profiles, p => p is null);
        Assert.DoesNotContain(settings.FanCurves, c => c is null);
        Assert.All(settings.FanCurves, c => Assert.DoesNotContain(c.Points, pt => pt is null));
        Assert.Null(settings.SavedPower);
    }

    [Fact]
    public void Normalize_ClearsForgedIsPresetFlagAndClampsProfile()
    {
        var forgedId = Guid.NewGuid();
        var settings = new AppSettings
        {
            Profiles =
            [
                new Profile
                {
                    Id = forgedId,
                    Name = "Forged",
                    IsPreset = true,
                    Power = new PowerSetting { Custom = true, StapmW = 200, SlowW = 200, FastW = 200 },
                    Fan = null!,
                },
            ],
        };

        SettingsStore.Normalize(settings);

        var p = settings.FindProfile(forgedId)!;
        Assert.False(p.IsPreset);
        Assert.NotNull(p.Fan);
        Assert.Equal(58, p.Power.FastW);
    }
}
