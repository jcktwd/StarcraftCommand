using System.Diagnostics;
using System.Management;

namespace StarcraftCommand.Hardware;

internal interface IEcWriter
{
    bool WriteByte(byte addr, byte value);
    bool SetBit(byte addr, int bit, bool on);
}

/// <summary>
/// ACPI Embedded Controller access over ports 0x62/0x66 via PawnIO's LpcACPIEC module.
/// Writes are limited to an allowlist of address -> bits that may change, and only on verified boards.
/// </summary>
internal sealed class EcController : IEcWriter, IDisposable
{
    private const byte Data = 0x62;
    private const byte CmdStatus = 0x66;
    private const byte Obf = 0x01;   // output buffer full: a byte is waiting at 0x62
    private const byte Ibf = 0x02;   // input buffer full: EC has not consumed our last byte
    private const byte ReadCmd = 0x80;
    private const byte WriteCmd = 0x81;

    private readonly PawnIO _pio;
    // Shared with LibreHardwareMonitor, Fan Control, NBFC etc. Windows' own EC driver does not take it,
    // so reads can occasionally lose their response; see ReadByte.
    private readonly Mutex _mutex;
    private readonly IReadOnlyDictionary<byte, byte> _writeMasks = new Dictionary<byte, byte>
    {
        [EcMap.Fwpm] = 0xFF,
        [EcMap.Flags] = 1 << EcMap.FnswBit,
    };

    public EcController()
    {
        EnsureSupportedBoard();
        _pio = new PawnIO("LpcACPIEC.bin");
        try
        {
            _mutex = new Mutex(false, @"Global\Access_EC");
        }
        catch
        {
            _pio.Dispose();
            throw;
        }
    }

    private static void EnsureSupportedBoard()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
        using var board = searcher.Get().OfType<ManagementObject>().FirstOrDefault();
        var manufacturer = (board?["Manufacturer"]?.ToString() ?? "").Trim();
        var product = (board?["Product"]?.ToString() ?? "").Trim();
        if (!manufacturer.Contains(EcMap.SupportedManufacturer, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(product, EcMap.SupportedBoard, StringComparison.OrdinalIgnoreCase))
        {
            throw new PlatformNotSupportedException(
                $"Unsupported board ({manufacturer} {product}); EC map is verified for {EcMap.SupportedManufacturer} {EcMap.SupportedBoard} only");
        }
    }

    private byte ReadPort(byte port) => (byte)_pio.Execute("ioctl_pio_read", [port], 1)[0];
    private void WritePort(byte port, byte value) => _pio.Execute("ioctl_pio_write", [port, value], 0);

    private bool WaitStatus(byte mask, bool set, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (((ReadPort(CmdStatus) & mask) != 0) == set) return true;
        }
        return false;
    }

    private byte? ReadOnce(byte addr)
    {
        if (!WaitStatus(Ibf, false, 50)) return null;
        WritePort(CmdStatus, ReadCmd);
        if (!WaitStatus(Ibf, false, 50)) return null;
        WritePort(Data, addr);
        // Good reads finish in <3 ms; a lost response never arrives
        if (!WaitStatus(Obf, true, 10)) return null;
        return ReadPort(Data);
    }

    private bool WriteOnce(byte addr, byte value)
    {
        if (!WaitStatus(Ibf, false, 50)) return false;
        WritePort(CmdStatus, WriteCmd);
        if (!WaitStatus(Ibf, false, 50)) return false;
        WritePort(Data, addr);
        if (!WaitStatus(Ibf, false, 50)) return false;
        WritePort(Data, value);
        return WaitStatus(Ibf, false, 50);
    }

    private void Lock()
    {
        try
        {
            if (!_mutex.WaitOne(500)) throw new TimeoutException("Access_EC mutex busy");
        }
        catch (AbandonedMutexException)
        {
            // Previous owner died holding it; we now own it
        }
    }

    /// <summary>Returns the first value seen twice in up to 8 transactions, or null.</summary>
    public byte? ReadByte(byte addr)
    {
        Lock();
        try { return ReadByteLocked(addr); }
        finally { _mutex.ReleaseMutex(); }
    }

    private byte? ReadByteLocked(byte addr)
    {
        var seen = new HashSet<byte>();
        for (var i = 0; i < 8; i++)
        {
            var v = ReadOnce(addr);
            if (v is null) continue;
            if (!seen.Add(v.Value)) return v;
        }
        return null;
    }

    /// <summary>Writes after checking the allowlist mask against the current value, then verifies the masked bits.</summary>
    public bool WriteByte(byte addr, byte value)
    {
        if (!_writeMasks.TryGetValue(addr, out var mask))
            throw new InvalidOperationException($"EC 0x{addr:X2} is not in the write allowlist");

        Lock();
        try { return WriteByteLocked(addr, value, mask); }
        finally { _mutex.ReleaseMutex(); }
    }

    private bool WriteByteLocked(byte addr, byte value, byte mask)
    {
        var cur = ReadByteLocked(addr) ?? throw new InvalidOperationException($"Could not read EC 0x{addr:X2} before writing");
        if (((cur ^ value) & ~mask & 0xFF) != 0)
            throw new InvalidOperationException($"Write 0x{cur:X2}->0x{value:X2} at EC 0x{addr:X2} would change bits outside mask 0x{mask:X2}");

        for (var i = 0; i < 3; i++)
        {
            if (!WriteOnce(addr, value)) continue;
            var back = ReadByteLocked(addr);
            if (back is not null && ((back.Value ^ value) & mask) == 0) return true;
        }
        return false;
    }

    /// <summary>Atomic read-modify-write of one bit under the EC mutex, leaving the others as the EC currently has them.</summary>
    public bool SetBit(byte addr, int bit, bool on)
    {
        if (!_writeMasks.TryGetValue(addr, out var mask))
            throw new InvalidOperationException($"EC 0x{addr:X2} is not in the write allowlist");

        Lock();
        try
        {
            var cur = ReadByteLocked(addr) ?? throw new InvalidOperationException($"Could not read EC 0x{addr:X2}");
            var next = on ? (byte)(cur | (1 << bit)) : (byte)(cur & ~(1 << bit));
            return WriteByteLocked(addr, next, mask);
        }
        finally { _mutex.ReleaseMutex(); }
    }

    public void Dispose()
    {
        _mutex.Dispose();
        _pio.Dispose();
    }
}
