using System.Management;
using Microsoft.Win32;
using StarcraftCommand.Services;

namespace StarcraftCommand.Hardware;

/// <summary>
/// HP BIOS WMI interface (root\wmi hpqBIntM.hpqBIOSInt4, "SECU" signature), thermal profile feature 0x4C.
/// Profile values follow HP's WMI enum (HPCC.Cross.CommonLib ...Wmi.ThermalProfileModeEnum):
/// Performance 0, Recommended 1, Cool 2, Quiet 3. PowerSaving (4) is rejected by this board's firmware.
/// This board has no "GM" (0x20008) command set, so HP's gaming fan/max-fan features don't exist here.
/// </summary>
internal static class HpWmi
{
    private const uint FeatureThermal = 0x4C;
    private static readonly byte[] SignSecu = "SECU"u8.ToArray();
    private const string AppRegPath = @"Software\HP\OMEN Ally\PerformanceControl";

    private static (uint Rc, byte[]? Data) Invoke(uint command, byte[] payload)
    {
        var scope = new ManagementScope(@"\\.\root\wmi");
        scope.Connect();
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM hpqBIntM"));
        using var instance = searcher.Get().OfType<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException("hpqBIntM not found (HP WMI unavailable)");

        using var inClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
        using var inData = inClass.CreateInstance();
        inData["Sign"] = SignSecu;
        inData["Command"] = command;
        inData["CommandType"] = FeatureThermal;
        inData["Size"] = 4u;
        inData["hpqBData"] = payload;

        using var inParams = instance.GetMethodParameters("hpqBIOSInt4");
        inParams["InData"] = inData;
        using var outParams = instance.InvokeMethod("hpqBIOSInt4", inParams, null);
        if (outParams?["OutData"] is not ManagementBaseObject outData) throw new InvalidOperationException("No OutData from hpqBIOSInt4");
        return (Convert.ToUInt32(outData["rwReturnCode"]), outData["Data"] as byte[]);
    }

    /// <summary>Returns the WMI profile value (0-3), or null if it can't be read.</summary>
    public static int? GetProfile()
    {
        try
        {
            var (rc, data) = Invoke(1, new byte[4]);
            return rc == 0 && data is { Length: > 0 } ? data[0] : null;
        }
        catch (Exception e)
        {
            AppLog.Write($"WMI get profile failed: {e.Message}");
            return null;
        }
    }

    /// <summary>Sets the WMI profile value; returns the firmware return code (0 = accepted).</summary>
    public static uint SetProfile(int wmiValue)
    {
        var (rc, _) = Invoke(2, [(byte)wmiValue, 0, 0, 0]);
        if (rc == 0) SyncHpAppRegistry(wmiValue);
        return rc;
    }

    // HP's app uses its own numbering (HPCC.Cross.PerformanceControl.PerformanceMode: Default 0, Performance 1)
    private static void SyncHpAppRegistry(int wmiValue)
    {
        var appValue = wmiValue switch { 0 => 1, 1 => 0, _ => wmiValue };
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppRegPath, true);
            key?.SetValue("Mode", appValue, RegistryValueKind.DWord);
        }
        catch (Exception e) { AppLog.Write($"HP app registry sync failed: {e.Message}"); }
    }
}
