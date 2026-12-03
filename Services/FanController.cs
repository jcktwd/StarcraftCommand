using StarcraftCommand.Hardware;
using StarcraftCommand.Models;

namespace StarcraftCommand.Services;

/// <summary>
/// Drives the fan through the EC: manual mode = FNSW (0x0F bit 3) set, target in FWPM (0x14) as RPM/100.
/// Findings it relies on (docs\EC_MAP.md): no EC watchdog, 900 RPM stalls, ~400 RPM jumps surge audibly,
/// FWPM is ignored while FNSW = 0, and FRPM echoes the target (not the real speed) while manual.
/// </summary>
internal sealed class FanController
{
    private const int MaxStepPerUpdate = 2;     // 200 RPM per 1 s update: large jumps surge
    private const int HysteresisC = 3;
    private const int MaxMissedTempReads = 5;

    private readonly IEcWriter _ec;
    private readonly Action<string> _log;

    private FanMode _mode;
    private int _fixedRpm;
    private int _failsafeC;
    private CurvePoint[] _curve = [];
    private byte? _applied;                     // FWPM currently written while manual
    private int _missedTempReads;

    public bool IsManual => _applied is not null;
    public int? TargetRpm => _applied * 100;
    public bool FailsafeActive { get; private set; }

    public FanController(IEcWriter ec, Action<string> log)
    {
        _ec = ec;
        _log = log;
    }

    /// <summary>Sets the behaviour to follow: the active profile's fan setting, or the flyout's override.</summary>
    public void Configure(FanSetting fan, FanCurve? curve, int failsafeC)
    {
        _mode = fan.Mode;
        _fixedRpm = fan.FixedRpm;
        _failsafeC = failsafeC;
        _curve = (curve?.Points ?? []).OrderBy(p => p.TempC).ToArray();
    }

    private static byte ToTarget(int rpm) =>
        (byte)Math.Clamp((int)Math.Round(rpm / 100.0), EcMap.MinTarget, EcMap.MaxTarget);

    /// <summary>Linear interpolation over the curve; flat beyond its ends.</summary>
    public static int CurveRpm(IReadOnlyList<CurvePoint> curve, double tempC)
    {
        if (curve.Count == 0) return EcMap.MaxRpm;
        if (tempC <= curve[0].TempC) return curve[0].Rpm;
        for (var i = 1; i < curve.Count; i++)
        {
            if (tempC <= curve[i].TempC)
            {
                var (a, b) = (curve[i - 1], curve[i]);
                return (int)(a.Rpm + (b.Rpm - a.Rpm) * (tempC - a.TempC) / Math.Max(1, b.TempC - a.TempC));
            }
        }
        return curve[^1].Rpm;
    }

    /// <summary>Called once per second with fresh EC readings.</summary>
    public void Update(int? tempC, byte? frpm, byte? flags)
    {
        _missedTempReads = tempC is null ? _missedTempReads + 1 : 0;

        if (_mode == FanMode.Auto)
        {
            FailsafeActive = false;
            var ecManual = flags is byte f && (f & (1 << EcMap.FnswBit)) != 0;
            if (IsManual || ecManual)
            {
                if (!IsManual) _log("EC was left in manual fan mode; releasing to EC");
                Release();
            }
            return;
        }

        FailsafeActive = (tempC ?? 0) >= _failsafeC || _missedTempReads >= MaxMissedTempReads;
        var goal = FailsafeActive ? EcMap.MaxTarget : _mode switch
        {
            FanMode.Max => EcMap.MaxTarget,
            FanMode.Fixed => ToTarget(_fixedRpm),
            _ => CurveTarget(tempC),
        };

        if (!IsManual)
        {
            // Start from where the fan physically is, so taking over doesn't jump the speed
            Enter((byte)Math.Clamp(frpm ?? goal, EcMap.MinTarget, EcMap.MaxTarget));
        }
        else if (flags is not null && (flags.Value & (1 << EcMap.FnswBit)) == 0)
        {
            _log($"FNSW was cleared externally; re-entering manual mode at {_applied * 100} RPM");
            Enter(_applied!.Value);
        }

        var current = _applied!.Value;
        var next = FailsafeActive
            ? goal
            : (byte)(current + Math.Clamp(goal - current, -MaxStepPerUpdate, MaxStepPerUpdate));
        if (next != current && _ec.WriteByte(EcMap.Fwpm, next)) _applied = next;
    }

    private byte CurveTarget(int? tempC)
    {
        if (tempC is null) return _applied ?? EcMap.MaxTarget;
        var up = ToTarget(CurveRpm(_curve, tempC.Value));
        // Only slow down once the temperature is HysteresisC below the point that sets the current speed
        if (_applied is byte cur && up < cur) return (byte)Math.Min(cur, ToTarget(CurveRpm(_curve, tempC.Value + HysteresisC)));
        return up;
    }

    private void Enter(byte target)
    {
        // Target first: FWPM is ignored while FNSW = 0, so the EC never sees 0xFF as a target
        if (!_ec.WriteByte(EcMap.Fwpm, target)) throw new InvalidOperationException("FWPM write did not verify");
        if (!_ec.SetBit(EcMap.Flags, EcMap.FnswBit, true)) throw new InvalidOperationException("FNSW set did not verify");
        _applied = target;
        _log($"Manual fan control on at {target * 100} RPM");
    }

    /// <summary>Hands control back to the EC. FNSW is cleared first so the 0xFF write is never seen as a target.</summary>
    public void Release()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (_ec.SetBit(EcMap.Flags, EcMap.FnswBit, false) && _ec.WriteByte(EcMap.Fwpm, EcMap.FwpmIdle))
                {
                    if (_applied is not null) _log("Fan released to EC");
                    _applied = null;
                    return;
                }
            }
            catch (Exception e) { _log($"Fan release attempt {i + 1} failed: {e.Message}"); }
            Thread.Sleep(100);
        }
        _log("FAN RELEASE FAILED: fan may stay at its last manual speed until the EC is reset");
    }
}
