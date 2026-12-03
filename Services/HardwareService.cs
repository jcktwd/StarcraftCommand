using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using StarcraftCommand.Hardware;
using StarcraftCommand.Models;

namespace StarcraftCommand.Services;

/// <summary>
/// Owns all hardware access. A single background thread samples telemetry, drives the fan and learns the
/// firmware's default limits once per second. EC/SMU access always happens under <see cref="_gate"/>, so it
/// never overlaps; slow non-EC work (WMI, power plan) runs outside it so telemetry keeps flowing.
/// </summary>
public sealed partial class HardwareService : IDisposable
{
    // The SMU enforces 90 % of any fast/slow PPT request on this platform (measured on battery and AC)
    private const double PptDerate = 0.9;
    private const double ToleranceW = 0.3;
    private const double ToleranceC = 0.5;
    private const long LearnAfterMs = 8_000;
    // Time for the firmware to push its own limits after a base change, before we check what's enforced
    private const long RestoreCheckAfterMs = 2_000;
    // After any Tctl write, wait before checking it again: the PM table we read is one refresh old, and a
    // write the SMU refused shouldn't be retried every second
    private const long TctlRecheckAfterMs = 30_000;
    // A new power source must hold this long before automation acts, so a loose plug doesn't flap profiles
    private const long PowerSourceSettleMs = 3_000;
    // Wait briefly after sleep/hibernate resume so HP BIOS finishes its own init before re-sending SMU limits
    private const long ResumeSettleMs = 4_000;

    /// <summary>
    /// Custom limits from an earlier profile that may still be enforced after switching away, checked by the
    /// sampling loop once due. Carried forward across quick successive switches so none is lost.
    /// </summary>
    private sealed record PendingRestore(Profile? PowerFrom, Profile? TempFrom, FirmwareBase Base, long DueMs);

    private readonly object _gate = new();
    private readonly object _applyGate = new();   // one profile switch at a time
    private PendingRestore? _pendingRestore;
    // Custom limits last applied to the SMU (kept separate from Settings.ActiveProfile, which SettingsWindow may overwrite before ApplyProfile runs)
    private Profile? _appliedPowerFrom;
    private Profile? _appliedTempFrom;
    private EcController? _ec;
    private SmuController? _smu;
    private FanController? _fan;
    private Thread? _thread;
    private volatile bool _stopping;
    private PmTable? _lastPm;
    private FanSetting? _fanOverride;
    private long _lastApplyMs = Environment.TickCount64;
    private long _lastFanControlCheckMs;
    private bool _fanControlRunning;
    private long _nextTctlCheckMs;
    private long? _resumeReapplyDueMs;
    private bool _suspended;
    // Automatic switching: the power source it last acted on (or found at start), a change waiting to settle,
    // and whether a manual choice is holding until the next change
    private bool? _settledOnAc;
    private long? _powerSourceDueMs;
    private bool _autoPaused;

    public AppSettings Settings { get; } = SettingsStore.Load();
    public Telemetry Latest { get; private set; } = new();
    public string? EcError { get; private set; }
    public string? SmuError { get; private set; }
    public string? SmuInfo => _smu is null ? null : $"SMU {_smu.Firmware}, PM table 0x{_smu.PmVersion:X}, codename {_smu.CodeName}";
    public FanSetting? FanOverride => _fanOverride;

    /// <summary>Raised on the background thread after each sample.</summary>
    public event Action<Telemetry>? Updated;

    public void Start()
    {
        try
        {
            _ec = new EcController();
            _fan = new FanController(_ec, AppLog.Write);
        }
        catch (Exception e)
        {
            EcError = $"EC unavailable ({e.Message}). Is PawnIO installed?";
            AppLog.Write(EcError);
        }

        try
        {
            _smu = new SmuController();
            if (!_smu.IsSupported) SmuError = $"SMU not supported (codename {_smu.CodeName}, table 0x{_smu.PmVersion:X})";
        }
        catch (Exception e)
        {
            SmuError = $"SMU unavailable ({e.Message})";
            AppLog.Write(SmuError);
        }

        // Trust the saved profile only if the firmware is still on its base (e.g. after a reboot it may differ)
        if (HpWmi.GetProfile() is int hp && (int)Settings.ActiveProfile.Base != hp &&
            Settings.Profiles.FirstOrDefault(p => p.IsPreset && (int)p.Base == hp) is { } hpPreset)
            Settings.ActiveProfileId = hpPreset.Id;
        var initial = Settings.ActiveProfile;
        _appliedPowerFrom = initial.Power.Custom ? initial : null;
        _appliedTempFrom = initial.Temp.Custom ? initial : null;
        // "Apply once": custom SMU limits are not re-sent at start; the drift badge shows if they're missing
        ConfigureFan();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _thread = new Thread(Loop) { IsBackground = true, Name = "Starcraft hardware" };
        _thread.Start();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            lock (_gate)
            {
                _suspended = true;
                try { _fan?.Release(); }
                catch (Exception ex) { AppLog.Write($"Fan release on suspend failed: {ex.Message}"); }
            }
            return;
        }
        if (e.Mode != PowerModes.Resume) return;
        lock (_gate)
        {
            _suspended = false;
            if (Settings.ActiveProfile.UsesSmu)
            {
                _resumeReapplyDueMs = Environment.TickCount64 + ResumeSettleMs;
                AppLog.Write("System resumed from sleep; scheduling SMU limit reapply");
            }
        }
    }

    private void Loop()
    {
        var sw = Stopwatch.StartNew();
        while (!_stopping)
        {
            var started = sw.ElapsedMilliseconds;
            try
            {
                var t = Sample();
                Latest = t;
                Updated?.Invoke(t);
            }
            catch (Exception e)
            {
                AppLog.Write($"Sample failed: {e.Message}");
            }
            var wait = 1000 - (int)(sw.ElapsedMilliseconds - started);
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    private Telemetry Sample()
    {
        lock (_gate)
        {
            int? cpu = null, hpMode = null;
            byte? frpm = null, flags = null;
            string? sampleEcError = EcError;
            if (_ec is not null)
            {
                try
                {
                    cpu = _ec.ReadByte(EcMap.Ctmp);
                    frpm = _ec.ReadByte(EcMap.Frpm);
                    flags = _ec.ReadByte(EcMap.Flags);
                    hpMode = _ec.ReadByte(EcMap.Profile);
                }
                catch (TimeoutException e)
                {
                    sampleEcError = $"EC busy ({e.Message})";
                    AppLog.Write(sampleEcError);
                }
                // Always tick the fan controller (unless suspending) even on EC read timeouts so missed-temp failsafe still counts
                if (!_suspended)
                {
                    try { _fan!.Update(cpu, frpm, flags); }
                    catch (TimeoutException e)
                    {
                        sampleEcError = $"EC busy ({e.Message})";
                        AppLog.Write(sampleEcError);
                    }
                }
            }

            if (_smu is { IsSupported: true }) _lastPm = _smu.ReadPmTable() ?? _lastPm;

            var nowMs = Environment.TickCount64;
            if (nowMs - _lastFanControlCheckMs > 5_000)
            {
                _fanControlRunning = Process.GetProcessesByName("FanControl").Length > 0;
                _lastFanControlCheckMs = nowMs;
            }

            var onAc = IsOnAc();
            var active = Settings.ActiveProfile;
            RunResumeReapply(active);
            RunPendingRestore();
            GuardFirmwareTctl(active);
            LearnFirmwareDefaults(active, hpMode, onAc);
            CheckPowerSource(onAc, active);

            return new Telemetry
            {
                CpuC = cpu,
                FanRpm = frpm * 100,
                FanManual = flags is byte f && (f & (1 << EcMap.FnswBit)) != 0,
                FanTargetRpm = _fan?.TargetRpm,
                HpMode = hpMode,
                Pm = _lastPm,
                OnAc = onAc,
                ProfileId = active.Id,
                FanOverride = _fanOverride,
                SmuDrift = HasDrifted(active, _lastPm),
                AutoSwitchPaused = _autoPaused && Settings.AutoSwitch.Enabled,
                FailsafeActive = _fan?.FailsafeActive ?? false,
                FanControlRunning = _fanControlRunning,
                EcError = sampleEcError,
                SmuError = SmuError,
            };
        }
    }

    // ---------- Profiles ----------

    /// <summary>
    /// Applies a profile: firmware base, CPU options, SMU power/Tctl, then fan. Clears any fan override.
    /// Only the SMU/EC part holds the hardware lock; WMI and the power plan run outside it so the sampling
    /// loop (and the flyout's live values) never stall during a switch. A manual choice (not
    /// <paramref name="automatic"/>) pauses power-source switching until the next plug/unplug.
    /// </summary>
    public void ApplyProfile(Guid id, bool automatic = false)
    {
        lock (_applyGate)
        {
            var sw = Stopwatch.StartNew();
            Profile next;
            lock (_gate)
            {
                next = Settings.FindProfile(id) ?? throw new ArgumentException("Unknown profile");
            }

            var rc = HpWmi.SetProfile((int)next.Base);
            if (rc != 0) throw new InvalidOperationException($"HP firmware rejected base {next.Base} (rc {rc})");
            var wmiMs = sw.ElapsedMilliseconds;

            ApplyCpu(next.Cpu);
            var cpuMs = sw.ElapsedMilliseconds - wmiMs;

            lock (_gate)
            {
                _suspended = false;
                _resumeReapplyDueMs = null;
                ApplySmu(next);
                Settings.ActiveProfileId = next.Id;
                _fanOverride = null;
                ConfigureFan();
                _lastApplyMs = Environment.TickCount64;
                if (!automatic) PauseAutoSwitch(next);
                SettingsStore.Save(Settings);
            }
            AppLog.Write($"Profile '{next.Name}' applied{(automatic ? " automatically" : "")} (base {next.Base}) in {sw.ElapsedMilliseconds} ms: " +
                         $"WMI {wmiMs}, CPU {cpuMs}, SMU/fan {sw.ElapsedMilliseconds - wmiMs - cpuMs}");
        }
    }

    private void ApplyCpu(CpuOptions cpu)
    {
        PowerSnapshot? snapshot;
        lock (_gate) snapshot = Settings.SavedPower;

        if (!cpu.IsTuned)
        {
            // Back to the user's own settings, if a tuned profile changed them
            if (snapshot is not null)
            {
                PowerPlan.Restore(snapshot);
                lock (_gate) Settings.SavedPower = null;
            }
            else if (!PowerPlan.IsBoostEnabled())
            {
                // Boost left off by something else: untuned profiles run with boost
                PowerPlan.Write(new Dictionary<CpuSetting, (uint, uint)> { [CpuSetting.Boost] = (2, 2) });
            }
            return;
        }

        if (snapshot is null)
        {
            var snap = PowerPlan.Capture();
            // Boost already off means another tool left it off; the user's normal state is on (Aggressive)
            var boost = snap.Values[CpuSetting.Boost];
            snap.Values[CpuSetting.Boost] = [boost[0] == 0 ? 2u : boost[0], boost[1] == 0 ? 2u : boost[1]];
            snapshot = snap;
            lock (_gate) Settings.SavedPower = snap;
        }

        // Anything this profile doesn't set comes from the user's own saved value
        var saved = snapshot.Values;
        (uint, uint) Saved(CpuSetting s) => (saved[s][0], saved[s][1]);
        (uint, uint) Both(int v) => ((uint)v, (uint)v);

        var values = new Dictionary<CpuSetting, (uint, uint)>
        {
            [CpuSetting.Boost] = cpu.Boost ? Saved(CpuSetting.Boost) : (0, 0),
            [CpuSetting.Epp] = cpu.Epp is int epp ? Both(epp) : Saved(CpuSetting.Epp),
            [CpuSetting.MaxFrequency] = cpu.MaxMHz > 0 ? Both(cpu.MaxMHz) : Saved(CpuSetting.MaxFrequency),
            [CpuSetting.MaxCores] = Saved(CpuSetting.MaxCores),
            [CpuSetting.MinCores] = Saved(CpuSetting.MinCores),
        };
        if (cpu.Cores > 0 && cpu.Cores < PowerPlan.CoreCount)
        {
            var pct = (uint)Math.Ceiling(cpu.Cores * 100.0 / PowerPlan.CoreCount);
            values[CpuSetting.MaxCores] = (pct, pct);
            // Min cores above max would contradict the limit (AC min defaults to 100 %)
            values[CpuSetting.MinCores] = (Math.Min(saved[CpuSetting.MinCores][0], pct), Math.Min(saved[CpuSetting.MinCores][1], pct));
        }
        PowerPlan.Write(values);
    }

    private void ApplySmu(Profile next)
    {
        if (_smu is not { IsSupported: true })
        {
            if (next.UsesSmu) AppLog.Write($"'{next.Name}' custom limits skipped: SMU unavailable");
            return;
        }

        // Which earlier profile's custom limits might still be enforced (the last applied one, or one a quick earlier switch left)
        var powerFrom = _appliedPowerFrom ?? _pendingRestore?.PowerFrom;
        var tempFrom = _appliedTempFrom ?? _pendingRestore?.TempFrom;

        if (next.Power.Custom)
        {
            foreach (var line in _smu.SetPowerLimits(next.Power.StapmW, next.Power.SlowW, next.Power.FastW, _lastPm?.FastLimit ?? 99))
                AppLog.Write($"SMU {line}");
            powerFrom = null;
        }
        if (next.Temp.Custom)
        {
            AppLog.Write($"SMU {_smu.SetTctl(next.Temp.TctlC)}");
            tempFrom = null;
        }

        _appliedPowerFrom = next.Power.Custom ? next : null;
        _appliedTempFrom = next.Temp.Custom ? next : null;

        // Instead of sleeping here while the firmware pushes its own limits, the sampling loop checks later
        _pendingRestore = powerFrom is null && tempFrom is null
            ? null
            : new PendingRestore(powerFrom, tempFrom, next.Base, Environment.TickCount64 + RestoreCheckAfterMs);
    }

    /// <summary>Called by the sampling loop: once due after sleep/hibernate resume, re-sends active custom SMU limits.</summary>
    private void RunResumeReapply(Profile active)
    {
        if (_resumeReapplyDueMs is not long due || Environment.TickCount64 < due) return;
        _resumeReapplyDueMs = null;
        if (!active.UsesSmu || _smu is not { IsSupported: true }) return;
        try
        {
            if (active.Power.Custom)
                foreach (var line in _smu.SetPowerLimits(active.Power.StapmW, active.Power.SlowW, active.Power.FastW, _lastPm?.FastLimit ?? 99))
                    AppLog.Write($"SMU resume {line}");
            if (active.Temp.Custom)
                AppLog.Write($"SMU resume {_smu.SetTctl(active.Temp.TctlC)}");
        }
        catch (Exception e)
        {
            AppLog.Write($"SMU resume reapply failed: {e.Message}");
        }
    }

    /// <summary>Called by the sampling loop: once due, restores any custom limits the firmware left behind.</summary>
    private void RunPendingRestore()
    {
        if (_pendingRestore is not { } pending || Environment.TickCount64 < pending.DueMs || _lastPm is not { } pm || _smu is null) return;
        _pendingRestore = null;
        try
        {
            if (pending.PowerFrom is { } p) RestorePower(p, pending.Base, pm);
            if (pending.TempFrom is { } t) RestoreTctl(t, pm);
        }
        catch (Exception e)
        {
            AppLog.Write($"Restoring firmware limits failed: {e.Message}");
        }
    }

    /// <summary>
    /// If the firmware left our custom power limits in place, restore its limits for the new base (requesting
    /// enforced / 0.9): learned values if we have them, otherwise the measured table. Not the EC's 0x0A-0x0C:
    /// they can lag more than 10 s behind a switch and still describe the previous mode.
    /// </summary>
    private void RestorePower(Profile previous, FirmwareBase newBase, PmTable pm)
    {
        if (Math.Abs(pm.SlowLimit - previous.Power.SlowW * PptDerate) > ToleranceW)
        {
            AppLog.Write("Firmware replaced the custom power limits itself");
            return;
        }

        var key = AppSettings.DefaultsKey(newBase, IsOnAc());
        double stapm, slow, fast;
        if (Settings.LearnedDefaults.TryGetValue(key, out var learned))
        {
            (stapm, slow, fast) = (learned.StapmW, learned.SlowW, learned.FastW);
            AppLog.Write($"Restoring learned {key} limits");
        }
        else
        {
            var f = Defaults.Firmware(newBase, IsOnAc());
            (stapm, slow, fast) = (f.StapmW, f.SlowW, f.FastW);
            AppLog.Write($"Restoring measured {key} limits (none learned yet)");
        }
        // Enforced values -> requests (the SMU applies 90 % of slow/fast); then keep fast >= slow >= STAPM
        slow = Math.Clamp(slow / PptDerate, 3, 58);
        fast = Math.Clamp(fast / PptDerate, slow, 58);
        stapm = Math.Clamp(stapm, 3, slow);
        foreach (var line in _smu!.SetPowerLimits(stapm, slow, fast, pm.FastLimit)) AppLog.Write($"SMU restore {line}");
    }

    /// <summary>
    /// If our custom Tctl is still enforced, put back the firmware's 100 °C. HP profile switches never re-send
    /// Tctl, so without this a custom value would follow the user into every other profile until a reboot.
    /// </summary>
    private void RestoreTctl(Profile previous, PmTable pm)
    {
        if (Math.Abs(pm.TctlLimit - previous.Temp.TctlC) > ToleranceC)
        {
            // Not ours any more; GuardFirmwareTctl still returns it to 100 °C if it isn't already
            AppLog.Write($"Custom Tctl already replaced (now {pm.TctlLimit:0} °C)");
            return;
        }
        SendFirmwareTctl("SMU restore");
    }

    /// <summary>
    /// While no custom Tctl is active, Tctl should be the firmware's 100 °C. Since nothing in the firmware ever
    /// resets it short of a reboot, a limit left by another tool (or by this app before a crash) would silently
    /// throttle every profile. Also covers startup: the first PM table read is checked like any other.
    /// </summary>
    private void GuardFirmwareTctl(Profile active)
    {
        var nowMs = Environment.TickCount64;
        if (active.Temp.Custom || _pendingRestore is not null || _lastPm is not { } pm || _smu is not { IsSupported: true }) return;
        if (nowMs < _nextTctlCheckMs || nowMs - _lastApplyMs < RestoreCheckAfterMs || pm.TctlLimit <= 0) return;
        if (Math.Abs(pm.TctlLimit - Defaults.FirmwareTctlC) <= ToleranceC) return;
        AppLog.Write($"Tctl is {pm.TctlLimit:0} °C but '{active.Name}' sets none; restoring the firmware's {Defaults.FirmwareTctlC} °C");
        SendFirmwareTctl("SMU");
    }

    private void SendFirmwareTctl(string logPrefix)
    {
        _nextTctlCheckMs = Environment.TickCount64 + TctlRecheckAfterMs;
        try
        {
            AppLog.Write($"{logPrefix} {_smu!.SetTctl(Defaults.FirmwareTctlC)}");
        }
        catch (Exception e)
        {
            AppLog.Write($"Restoring Tctl failed: {e.Message}");
        }
    }

    /// <summary>
    /// While the firmware is in charge of power (no custom power limits), record what it enforces for this base
    /// and power source. Tctl isn't learned: it's a constant 100 °C (see <see cref="Defaults.FirmwareTctlC"/>).
    /// </summary>
    private void LearnFirmwareDefaults(Profile active, int? hpMode, bool onAc)
    {
        if (active.Power.Custom || _lastPm is not { } pm || hpMode != (int)active.Base) return;
        if (Environment.TickCount64 - _lastApplyMs < LearnAfterMs || pm.SlowLimit <= 0) return;
        if (!float.IsFinite(pm.StapmLimit) || !float.IsFinite(pm.SlowLimit) || !float.IsFinite(pm.FastLimit)) return;
        if (pm.StapmLimit is < 3 or > 58 || pm.SlowLimit is < 3 or > 58 || pm.FastLimit is < 3 or > 58) return;

        var key = AppSettings.DefaultsKey(active.Base, onAc);
        Settings.LearnedDefaults.TryGetValue(key, out var known);
        // STAPM is recorded but not compared: HP firmware adjusts it continuously
        if (known is not null && Math.Abs(known.SlowW - pm.SlowLimit) < 0.1 && Math.Abs(known.FastW - pm.FastLimit) < 0.1) return;

        Settings.LearnedDefaults[key] = new FirmwareDefaults
        {
            StapmW = Math.Round(pm.StapmLimit, 1),
            SlowW = Math.Round(pm.SlowLimit, 1),
            FastW = Math.Round(pm.FastLimit, 1),
            Learned = DateTime.Now,
        };
        SettingsStore.Save(Settings);
        AppLog.Write($"Learned {key}: STAPM {pm.StapmLimit:0.0} slow {pm.SlowLimit:0.0} fast {pm.FastLimit:0.0} W");
    }

    // ---------- Automatic switching ----------

    /// <summary>
    /// Once a new power source has held for <see cref="PowerSourceSettle"/>, apply the profile chosen for it.
    /// Only a change triggers this (not startup), so a manual choice naturally lasts until the next plug/unplug;
    /// a change also ends that pause. Polled here rather than via SystemEvents so it shares the loop's lock.
    /// </summary>
    private void CheckPowerSource(bool onAc, Profile active)
    {
        // A pause from before automation was switched off shouldn't greet the user when it's switched back on
        if (!Settings.AutoSwitch.Enabled) _autoPaused = false;
        if (_settledOnAc is null)
        {
            _settledOnAc = onAc;
            return;
        }
        if (onAc == _settledOnAc)
        {
            _powerSourceDueMs = null;   // unchanged, or a plug that flapped back
            return;
        }
        var nowMs = Environment.TickCount64;
        _powerSourceDueMs ??= nowMs + PowerSourceSettleMs;
        if (nowMs < _powerSourceDueMs) return;

        _settledOnAc = onAc;
        _powerSourceDueMs = null;
        _autoPaused = false;
        var rule = Settings.AutoSwitch;
        AppLog.Write($"Power source is now {(onAc ? "AC" : "battery")}");
        if (!rule.Enabled || rule.For(onAc) is not Guid id || id == active.Id || Settings.FindProfile(id) is not { } target) return;

        // ApplyProfile takes this lock itself and runs WMI, so it can't run inside the sample
        Task.Run(() =>
        {
            try { ApplyProfile(id, automatic: true); }
            catch (Exception e) { AppLog.Write($"Automatic switch to '{target.Name}' failed: {e.Message}"); }
        });
    }

    /// <summary>
    /// A manual choice counts as the answer to the current power source: a change still settling is dropped, and
    /// the footer shows a pause if the choice differs from the rule. Called under <see cref="_gate"/>.
    /// </summary>
    private void PauseAutoSwitch(Profile chosen)
    {
        var onAc = IsOnAc();
        _settledOnAc = onAc;
        _powerSourceDueMs = null;
        _autoPaused = Settings.AutoSwitch.For(onAc) is Guid rule && rule != chosen.Id;
    }

    private static bool HasDrifted(Profile active, PmTable? pm)
    {
        if (pm is null) return false;
        if (active.Power.Custom &&
            (Math.Abs(pm.SlowLimit - active.Power.SlowW * PptDerate) > ToleranceW ||
             Math.Abs(pm.FastLimit - active.Power.FastW * PptDerate) > ToleranceW)) return true;
        return active.Temp.Custom && Math.Abs(pm.TctlLimit - active.Temp.TctlC) > ToleranceC;
    }

    /// <summary>Re-sends the active profile's custom SMU limits (the drift badge's "Reapply").</summary>
    public void ReapplySmu()
    {
        lock (_gate)
        {
            var p = Settings.ActiveProfile;
            if (_smu is not { IsSupported: true }) return;
            if (p.Power.Custom)
                foreach (var line in _smu.SetPowerLimits(p.Power.StapmW, p.Power.SlowW, p.Power.FastW, _lastPm?.FastLimit ?? 99))
                    AppLog.Write($"SMU reapply {line}");
            if (p.Temp.Custom) AppLog.Write($"SMU reapply {_smu.SetTctl(p.Temp.TctlC)}");
        }
    }

    // ---------- Fan ----------

    private void ConfigureFan()
    {
        var fan = _fanOverride ?? Settings.ActiveProfile.Fan;
        _fan?.Configure(fan, Settings.FindCurve(fan.CurveId), Settings.FailsafeC);
    }

    /// <summary>Temporary fan override from the flyout (null = follow the profile). Cleared by any profile change.</summary>
    public void SetFanOverride(FanSetting? fan)
    {
        lock (_gate)
        {
            _suspended = false;
            _fanOverride = fan;
            ConfigureFan();
        }
    }

    // ---------- Settings ----------

    /// <summary>Reads a consistent snapshot from <see cref="Settings"/> under the hardware lock.</summary>
    public T ReadSettings<T>(Func<AppSettings, T> read)
    {
        lock (_gate) return read(Settings);
    }

    /// <summary>Applies edits made in the settings window; the active profile's fan changes take effect at once.</summary>
    public void UpdateSettings(Action<AppSettings> edit)
    {
        lock (_gate)
        {
            edit(Settings);
            ConfigureFan();
            SettingsStore.Save(Settings);
        }
    }

    /// <summary>Raw EC bytes for the diagnostics view.</summary>
    public IReadOnlyDictionary<byte, byte?> ReadEcBytes(IEnumerable<byte> addresses)
    {
        lock (_gate)
        {
            var result = new Dictionary<byte, byte?>();
            foreach (var a in addresses)
            {
                try { result[a] = _ec?.ReadByte(a); }
                catch (TimeoutException) { result[a] = null; }
            }
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static bool IsOnAc() => GetSystemPowerStatus(out var s) && s.AcLineStatus == 1;

    /// <summary>Stops sampling and hands the fan back to the EC. Safe to call more than once.</summary>
    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _stopping = true;
        _thread?.Join(2000);
        lock (_gate)
        {
            try { _fan?.Release(); } catch (Exception e) { AppLog.Write($"Release on exit failed: {e.Message}"); }
            _ec?.Dispose();
            _smu?.Dispose();
            _ec = null;
            _smu = null;
            _fan = null;
        }
    }
}
