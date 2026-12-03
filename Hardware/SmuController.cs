namespace StarcraftCommand.Hardware;

/// <summary>Live values from the Renoir PM table (version 0x370005, RyzenAdj layout, verified against EC).</summary>
public sealed record PmTable(
    float StapmLimit, float StapmValue,
    float FastLimit, float FastValue,
    float SlowLimit, float SlowValue,
    float TctlLimit, float TctlValue,
    float SkinLimit, float SkinValue,
    IReadOnlyList<float> Raw);

/// <summary>
/// AMD SMU access via PawnIO's RyzenSMU module. Renoir only.
/// Power limits go to the MP1 mailbox by hand (as UXTU does): the module's own send_smu_command
/// targets the RSMU mailbox, whose message IDs differ. Only the messages in <see cref="Allowed"/> can be sent.
/// </summary>
internal sealed class SmuController : IDisposable
{
    private const uint Mp1Msg = 0x3B10528;
    private const uint Mp1Rsp = 0x3B10564;
    private const uint Mp1Arg = 0x3B10998;
    private const uint RenoirPmVersion = 0x370005;
    private const int RenoirCodeName = 1;   // module's enum: CPU_Renoir = 1

    public const int MsgStapm = 0x14;
    public const int MsgFast = 0x15;
    public const int MsgSlow = 0x16;
    public const int MsgTctl = 0x19;
    private static readonly HashSet<int> Allowed = [MsgStapm, MsgFast, MsgSlow, MsgTctl];

    private static readonly Dictionary<uint, string> Responses = new()
    {
        [0x01] = "OK", [0xFF] = "FAILED", [0xFE] = "UNKNOWN_CMD", [0xFD] = "REJECTED_PREREQ", [0xFC] = "REJECTED_BUSY",
    };

    private readonly PawnIO _pio;
    // The module asks callers to hold this; UXTU and other SMU tools use the same name
    private readonly Mutex _mutex;
    private bool _tableRequested;

    public int CodeName { get; }
    public string Firmware { get; }
    public uint PmVersion { get; }
    public bool IsSupported => CodeName == RenoirCodeName && PmVersion == RenoirPmVersion;

    public SmuController()
    {
        _pio = new PawnIO("RyzenSMU.bin");
        try
        {
            _mutex = new Mutex(false, @"Global\Access_PCI");
        }
        catch
        {
            _pio.Dispose();
            throw;
        }
        try
        {
            Lock();
            try
            {
                CodeName = (int)_pio.Execute("ioctl_get_code_name", [], 1)[0];
                var v = (uint)_pio.Execute("ioctl_get_smu_version", [], 1)[0];
                Firmware = $"{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
                PmVersion = (uint)_pio.Execute("ioctl_resolve_pm_table", [], 2)[0];
            }
            finally { _mutex.ReleaseMutex(); }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Lock()
    {
        try
        {
            if (!_mutex.WaitOne(500)) throw new TimeoutException("Access_PCI mutex busy");
        }
        catch (AbandonedMutexException) { }
    }

    /// <summary>
    /// Returns the table from the previous refresh and requests the next one, so a 1 Hz caller never waits.
    /// Returns null on the first call.
    /// </summary>
    public PmTable? ReadPmTable()
    {
        if (!IsSupported) return null;
        Lock();
        try
        {
            PmTable? table = null;
            if (_tableRequested)
            {
                var cells = _pio.Execute("ioctl_read_pm_table", [], 13);
                // Each 64-bit cell holds two little-endian float32s
                var f = new float[26];
                for (var i = 0; i < 13; i++)
                {
                    var b = BitConverter.GetBytes(cells[i]);
                    f[2 * i] = BitConverter.ToSingle(b, 0);
                    f[2 * i + 1] = BitConverter.ToSingle(b, 4);
                }
                table = new PmTable(f[0], f[1], f[2], f[3], f[4], f[5], f[16], f[17], f[22], f[23], f);
            }
            _pio.Execute("ioctl_update_pm_table", [], 0);
            _tableRequested = true;
            return table;
        }
        finally { _mutex.ReleaseMutex(); }
    }

    private uint ReadReg(uint addr) => (uint)_pio.Execute("ioctl_read_smu_register", [addr], 1)[0];
    private void WriteReg(uint addr, uint value) => _pio.Execute("ioctl_write_smu_register", [addr, value], 0);

    // The response register is 0 while the SMU is busy
    private uint WaitResponse(int timeoutMs = 500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var rsp = ReadReg(Mp1Rsp);
            if (rsp != 0) return rsp;
        }
        return 0;
    }

    /// <summary>Sends one allowlisted MP1 message; returns "OK" on success, otherwise the SMU's response name.</summary>
    private string Send(int msg, uint arg)
    {
        if (!Allowed.Contains(msg)) throw new InvalidOperationException($"MP1 message 0x{msg:X2} is not allowlisted");
        Lock();
        try
        {
            if (WaitResponse() == 0) return "TIMEOUT";
            WriteReg(Mp1Rsp, 0);
            WriteReg(Mp1Arg, arg);
            for (uint i = 1; i < 6; i++) WriteReg(Mp1Arg + 4 * i, 0);
            WriteReg(Mp1Msg, (uint)msg);
            var rsp = WaitResponse();
            return rsp == 0 ? "TIMEOUT" : Responses.GetValueOrDefault(rsp, $"0x{rsp:X2}");
        }
        finally { _mutex.ReleaseMutex(); }
    }

    /// <summary>
    /// Sets STAPM / slow / fast limits in watts. The SMU expects fast >= slow >= STAPM, so limits are
    /// lowered STAPM-first and raised fast-first. Note the SMU enforces 90 % of fast/slow on this platform.
    /// </summary>
    public IReadOnlyList<string> SetPowerLimits(double stapmW, double slowW, double fastW, double currentFastLimit)
    {
        if (!IsSupported) throw new InvalidOperationException("SMU limits are only supported on Renoir");
        if (!(fastW >= slowW && slowW >= stapmW)) throw new ArgumentException("Limits must satisfy fast >= slow >= STAPM");
        if (stapmW < 3 || fastW > 58) throw new ArgumentOutOfRangeException(nameof(stapmW), "Limits must be within 3-58 W");

        var steps = new (int Msg, double W)[] { (MsgStapm, stapmW), (MsgSlow, slowW), (MsgFast, fastW) };
        if (fastW >= currentFastLimit) Array.Reverse(steps);
        return steps.Select(s => $"0x{s.Msg:X2} {s.W:0.0} W -> {Send(s.Msg, (uint)Math.Round(s.W * 1000))}").ToList();
    }

    /// <summary>Sets the Tctl temperature limit (°C) at which the SMU throttles the CPU.</summary>
    public string SetTctl(int celsius)
    {
        if (!IsSupported) throw new InvalidOperationException("SMU limits are only supported on Renoir");
        if (celsius is < 60 or > 100) throw new ArgumentOutOfRangeException(nameof(celsius), "Tctl must be within 60-100 °C");
        return $"0x{MsgTctl:X2} {celsius} C -> {Send(MsgTctl, (uint)celsius)}";
    }

    public void Dispose()
    {
        _mutex.Dispose();
        _pio.Dispose();
    }
}
