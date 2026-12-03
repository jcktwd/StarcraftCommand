using System.Runtime.InteropServices;

namespace StarcraftCommand.Services;

/// <summary>Shared Win32 plumbing for the low-level input hooks below.</summary>
internal static partial class LowLevelHookNative
{
    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWindowsHookEx(IntPtr hhk);

    [LibraryImport("user32.dll")]
    public static partial IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    // LibraryImport binds the exact name: there is no "GetModuleHandle", only the A/W variants
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandle(string? name);

    public static IntPtr Install(int hookId, HookProc proc)
    {
        var hook = SetWindowsHookEx(hookId, proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero) throw new InvalidOperationException($"SetWindowsHookEx({hookId}) failed ({Marshal.GetLastWin32Error()})");
        return hook;
    }
}

/// <summary>
/// Low-level keyboard hook, installed only while the HP-key switcher is showing. The HP key arrives as a WMI
/// event rather than a key press, so Windows won't give the flyout keyboard focus; this hook lets the arrow
/// keys, Enter and Esc reach the switcher anyway, and stops them reaching the app underneath.
/// Must be created on a thread with a message loop (the WPF UI thread); the handler must return quickly.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;

    private readonly LowLevelHookNative.HookProc _proc;   // kept alive: the OS holds a pointer to it
    private readonly Func<int, bool> _onKeyDown;
    private readonly HashSet<int> _swallowed = [];
    private IntPtr _hook;

    /// <param name="onKeyDown">Receives the virtual-key code; return true to swallow the key.</param>
    public KeyboardHook(Func<int, bool> onKeyDown)
    {
        _onKeyDown = onKeyDown;
        _proc = Callback;
        _hook = LowLevelHookNative.Install(WhKeyboardLl, _proc);
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var vk = Marshal.ReadInt32(lParam);   // KBDLLHOOKSTRUCT.vkCode
                var msg = (int)wParam;
                if (msg is WmKeyDown or WmSysKeyDown && _onKeyDown(vk))
                {
                    _swallowed.Add(vk);
                    return 1;
                }
                // Swallow the matching key-up too, so the app underneath never sees half a key press
                if (msg is WmKeyUp or WmSysKeyUp && _swallowed.Remove(vk)) return 1;
            }
            catch (Exception e)
            {
                AppLog.Write($"KeyboardHook callback error: {e.Message}");
            }
        }
        return LowLevelHookNative.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        LowLevelHookNative.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>
/// Low-level mouse hook, installed while the flyout is visible, to notice clicks outside it. The flyout often
/// can't become the active window (the HP key isn't user input to this app), so it never gets a Deactivated
/// event; this is how "click anywhere else to dismiss" works regardless. Clicks are observed, never swallowed.
/// </summary>
internal sealed class MouseHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201, WmRButtonDown = 0x0204, WmMButtonDown = 0x0207;

    private readonly LowLevelHookNative.HookProc _proc;
    private readonly Action<int, int> _onButtonDown;
    private IntPtr _hook;

    /// <param name="onButtonDown">Receives the click position in physical screen pixels.</param>
    public MouseHook(Action<int, int> onButtonDown)
    {
        _onButtonDown = onButtonDown;
        _proc = Callback;
        _hook = LowLevelHookNative.Install(WhMouseLl, _proc);
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (int)wParam is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            try
            {
                // MSLLHOOKSTRUCT starts with POINT pt { int x; int y; }
                _onButtonDown(Marshal.ReadInt32(lParam), Marshal.ReadInt32(lParam, 4));
            }
            catch (Exception e)
            {
                AppLog.Write($"MouseHook callback error: {e.Message}");
            }
        }
        return LowLevelHookNative.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        LowLevelHookNative.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
