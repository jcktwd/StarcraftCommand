using StarcraftCommand.Hardware;
using StarcraftCommand.Models;
using StarcraftCommand.Services;
using Xunit;

namespace StarcraftCommand.Tests;

public sealed class FanControllerTests
{
    private sealed class FakeEc : IEcWriter
    {
        public byte Fwpm { get; private set; } = EcMap.FwpmIdle;
        public byte Flags { get; set; } = 0x01; // FANE = 1, FNSW = 0
        public List<(byte Addr, byte Value)> Writes { get; } = [];

        public bool WriteByte(byte addr, byte value)
        {
            Writes.Add((addr, value));
            if (addr == EcMap.Fwpm) Fwpm = value;
            else if (addr == EcMap.Flags) Flags = value;
            return true;
        }

        public bool SetBit(byte addr, int bit, bool on)
        {
            var next = on ? (byte)(Flags | (1 << bit)) : (byte)(Flags & ~(1 << bit));
            return WriteByte(addr, next);
        }
    }

    private static FanCurve SampleCurve() => new()
    {
        Name = "Test",
        Points =
        [
            new() { TempC = 50, Rpm = 2000 },
            new() { TempC = 70, Rpm = 4000 },
            new() { TempC = 85, Rpm = 6100 },
        ],
    };

    [Fact]
    public void CurveRpm_InterpolatesAndClampsEnds()
    {
        var pts = SampleCurve().Points;
        Assert.Equal(2000, FanController.CurveRpm(pts, 40));
        Assert.Equal(3000, FanController.CurveRpm(pts, 60));
        Assert.Equal(6100, FanController.CurveRpm(pts, 95));
        Assert.Equal(EcMap.MaxRpm, FanController.CurveRpm([], 50));
    }

    [Fact]
    public void AutoMode_ReleasesStuckEcManualFlagOnStartup()
    {
        var ec = new FakeEc { Flags = 0x01 | (1 << EcMap.FnswBit) };
        var fan = new FanController(ec, _ => { });
        fan.Configure(new FanSetting { Mode = FanMode.Auto }, null, failsafeC: 90);

        fan.Update(tempC: 55, frpm: 0x11, flags: ec.Flags);

        Assert.Equal(0, ec.Flags & (1 << EcMap.FnswBit));
        Assert.Equal(EcMap.FwpmIdle, ec.Fwpm);
        Assert.False(fan.IsManual);
    }

    [Fact]
    public void FixedMode_RampsGraduallyByMax200RpmPerTick()
    {
        var ec = new FakeEc();
        var fan = new FanController(ec, _ => { });
        fan.Configure(new FanSetting { Mode = FanMode.Fixed, FixedRpm = 4000 }, null, failsafeC: 90);

        // Start from 2000 RPM (0x14): enters at 2000, ramps by +200 -> 2200
        fan.Update(tempC: 55, frpm: 20, flags: ec.Flags);
        Assert.Equal(2200, fan.TargetRpm);
        Assert.Equal(22, ec.Fwpm);

        fan.Update(tempC: 55, frpm: 22, flags: ec.Flags);
        Assert.Equal(2400, fan.TargetRpm);
    }

    [Fact]
    public void HighTempFailsafe_JumpsImmediatelyToMaxWithoutRampLimit()
    {
        var ec = new FakeEc();
        var fan = new FanController(ec, _ => { });
        fan.Configure(new FanSetting { Mode = FanMode.Fixed, FixedRpm = 2000 }, null, failsafeC: 90);

        fan.Update(tempC: 90, frpm: 20, flags: ec.Flags);

        Assert.True(fan.FailsafeActive);
        Assert.Equal(EcMap.MaxRpm, fan.TargetRpm);
        Assert.Equal(EcMap.MaxTarget, ec.Fwpm);
    }

    [Fact]
    public void MissedTempReads_TriggersFailsafeOnFifthMiss()
    {
        var ec = new FakeEc();
        var fan = new FanController(ec, _ => { });
        fan.Configure(new FanSetting { Mode = FanMode.Fixed, FixedRpm = 2000 }, null, failsafeC: 90);

        for (var i = 0; i < 4; i++)
        {
            fan.Update(tempC: null, frpm: 20, flags: ec.Flags);
            Assert.False(fan.FailsafeActive);
        }

        fan.Update(tempC: null, frpm: 20, flags: ec.Flags);
        Assert.True(fan.FailsafeActive);
        Assert.Equal(EcMap.MaxRpm, fan.TargetRpm);
    }

    [Fact]
    public void CurveMode_HysteresisHoldsSpeedUntilTempDropsBy3C()
    {
        var ec = new FakeEc();
        var fan = new FanController(ec, _ => { });
        fan.Configure(new FanSetting { Mode = FanMode.Curve }, SampleCurve(), failsafeC: 90);

        // At 70 C, curve wants 4000 RPM (40). Start already at 4000 RPM.
        fan.Update(tempC: 70, frpm: 40, flags: ec.Flags);
        Assert.Equal(4000, fan.TargetRpm);

        // Cooling by 2 C (68 C): within 3 C hysteresis, should stay at 4000 RPM.
        fan.Update(tempC: 68, frpm: 40, flags: ec.Flags);
        Assert.Equal(4000, fan.TargetRpm);

        // Cooling by 4 C (66 C): past 3 C hysteresis, ramps down by 100 RPM (66 + 3 = 69 C -> 3900 RPM).
        fan.Update(tempC: 66, frpm: 40, flags: ec.Flags);
        Assert.Equal(3900, fan.TargetRpm);
    }
}
