using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace StarcraftCommand.Hardware;

/// <summary>
/// A PawnIO session with one signed module loaded from this assembly's embedded resources.
/// PawnIO only runs modules signed by its author, and each module only exposes narrow operations.
/// </summary>
internal sealed partial class PawnIO : IDisposable
{
    private const string LibName = "PawnIOLib";
    private static readonly string LibPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");

    static PawnIO()
    {
        // Resolve PawnIOLib.dll strictly from Program Files (admin-writable only).
        // Never return IntPtr.Zero for PawnIOLib, which would allow fallback to the app directory or PATH.
        NativeLibrary.SetDllImportResolver(typeof(PawnIO).Assembly, (name, _, _) =>
        {
            if (name != LibName) return IntPtr.Zero;
            if (!File.Exists(LibPath))
                throw new DllNotFoundException($"PawnIO library not found at {LibPath}. Install PawnIO first.");
            return NativeLibrary.Load(LibPath);
        });
    }

    [LibraryImport(LibName)]
    private static partial int pawnio_open(out IntPtr handle);

    [LibraryImport(LibName)]
    private static partial int pawnio_load(IntPtr handle, byte[] blob, nuint size);

    [LibraryImport(LibName, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int pawnio_execute(IntPtr handle, string name, ulong[] input, nuint inSize,
        ulong[] output, nuint outSize, out nuint returned);

    [LibraryImport(LibName)]
    private static partial int pawnio_close(IntPtr handle);

    private IntPtr _handle;

    public PawnIO(string moduleResource)
    {
        Check(pawnio_open(out _handle), "pawnio_open");
        try
        {
            var blob = LoadResource(moduleResource);
            // The module validates the CPU/platform at load, so unsupported hardware fails here
            Check(pawnio_load(_handle, blob, (nuint)blob.Length), $"pawnio_load({moduleResource})");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static byte[] LoadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded module {name} missing");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Runs a module function; returns <paramref name="outCells"/> 64-bit output cells.</summary>
    public ulong[] Execute(string function, ulong[] input, int outCells)
    {
        var output = new ulong[Math.Max(outCells, 1)];
        Check(pawnio_execute(_handle, function, input, (nuint)input.Length, output, (nuint)outCells, out _), function);
        return output;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed: HRESULT 0x{hr:X8}");
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            pawnio_close(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
