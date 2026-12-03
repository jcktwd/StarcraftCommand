using System.Runtime.InteropServices;

namespace StarcraftCommand.Hardware;

/// <summary>Processor settings in the active Windows power plan (AC and DC values).</summary>
public enum CpuSetting { Boost, Epp, MaxFrequency, MinCores, MaxCores }

/// <summary>AC/DC values for each <see cref="CpuSetting"/>, used to save and restore the user's own settings.</summary>
public sealed class PowerSnapshot
{
    public Dictionary<CpuSetting, uint[]> Values { get; set; } = [];
}

/// <summary>
/// Reads and writes processor settings of the active power plan via powrprof.dll, including hidden ones
/// (EPP, max frequency, core parking). Renoir exposes only 2000/1700/1400 MHz P-states (SSDT _PSS, no _CPC).
/// </summary>
internal static partial class PowerPlan
{
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

    private static readonly Dictionary<CpuSetting, Guid> Guids = new()
    {
        [CpuSetting.Boost] = new("be337238-0d82-4146-a960-4f3749d470c7"),        // 0 disabled, 2 aggressive
        [CpuSetting.Epp] = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"),          // 0 performance .. 100 efficiency
        [CpuSetting.MaxFrequency] = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100"), // MHz, 0 = no cap
        [CpuSetting.MinCores] = new("0cc5b647-c1df-4637-891a-dec35c318583"),     // % of cores kept unparked
        [CpuSetting.MaxCores] = new("ea062031-0e34-4ff1-9b6d-eb1059334028"),     // % of cores allowed unparked
    };

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadACValueIndex(IntPtr root, in Guid scheme, in Guid sub, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadDCValueIndex(IntPtr root, in Guid scheme, in Guid sub, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerWriteACValueIndex(IntPtr root, in Guid scheme, in Guid sub, in Guid setting, uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerWriteDCValueIndex(IntPtr root, in Guid scheme, in Guid sub, in Guid setting, uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveScheme(IntPtr root, in Guid scheme);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr mem);

    private static Guid ActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0) throw new InvalidOperationException("PowerGetActiveScheme failed");
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    public static (uint Ac, uint Dc) Read(CpuSetting setting)
    {
        var scheme = ActiveScheme();
        var guid = Guids[setting];
        if (PowerReadACValueIndex(IntPtr.Zero, scheme, SubProcessor, guid, out var ac) != 0 ||
            PowerReadDCValueIndex(IntPtr.Zero, scheme, SubProcessor, guid, out var dc) != 0)
            throw new InvalidOperationException($"Reading {setting} failed");
        return (ac, dc);
    }

    /// <summary>Writes several settings (AC and DC) and re-applies the plan once.</summary>
    public static void Write(IReadOnlyDictionary<CpuSetting, (uint Ac, uint Dc)> values)
    {
        var scheme = ActiveScheme();
        foreach (var (setting, v) in values)
        {
            var guid = Guids[setting];
            if (PowerWriteACValueIndex(IntPtr.Zero, scheme, SubProcessor, guid, v.Ac) != 0 ||
                PowerWriteDCValueIndex(IntPtr.Zero, scheme, SubProcessor, guid, v.Dc) != 0)
                throw new InvalidOperationException($"Writing {setting} failed");
        }
        // Re-activating the scheme makes Windows apply the new values immediately
        PowerSetActiveScheme(IntPtr.Zero, scheme);
    }

    public static PowerSnapshot Capture()
    {
        var snap = new PowerSnapshot();
        foreach (var s in Enum.GetValues<CpuSetting>())
        {
            var (ac, dc) = Read(s);
            snap.Values[s] = [ac, dc];
        }
        return snap;
    }

    public static void Restore(PowerSnapshot snap) =>
        Write(snap.Values.ToDictionary(kv => kv.Key, kv => (kv.Value[0], kv.Value[1])));

    public static bool IsBoostEnabled()
    {
        try { return Read(CpuSetting.Boost).Ac != 0; }
        catch { return true; }
    }

    public static int CoreCount => Environment.ProcessorCount;
}
