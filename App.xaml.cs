using System.Diagnostics;
using System.Windows;
using StarcraftCommand.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace StarcraftCommand;

public partial class App : System.Windows.Application
{
    private static Mutex? _mutex;
    private HardwareService? _hw;

    private static bool AnotherInstanceRunning()
    {
        var myPid = Environment.ProcessId;
        var procs = Process.GetProcessesByName("StarcraftCommand");
        try { return procs.Any(p => p.Id != myPid); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--exit", StringComparer.OrdinalIgnoreCase))
        {
            StarcraftCommand.MainWindow.PostMessage((IntPtr)0xFFFF, StarcraftCommand.MainWindow.WmExitApp, IntPtr.Zero, IntPtr.Zero);
            Shutdown();
            return;
        }

        try
        {
            _mutex = new Mutex(true, "Global\\StarcraftCommand_SingleInstance", out var createdNew);
            if (!createdNew)
            {
                _mutex.Dispose();
                _mutex = null;
                if (AnotherInstanceRunning())
                {
                    // Ask the running instance to show its flyout
                    StarcraftCommand.MainWindow.PostMessage((IntPtr)0xFFFF, StarcraftCommand.MainWindow.WmShowWidget, IntPtr.Zero, IntPtr.Zero);
                    Shutdown();
                    return;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            if (AnotherInstanceRunning())
            {
                StarcraftCommand.MainWindow.PostMessage((IntPtr)0xFFFF, StarcraftCommand.MainWindow.WmShowWidget, IntPtr.Zero, IntPtr.Zero);
                Shutdown();
                return;
            }
        }

        base.OnStartup(e);
        AppLog.Write("Starting");

        // There is no EC watchdog: if this process dies in manual fan mode, the fan stays put.
        // So every exit path hands the fan back to the EC.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AppLog.Write($"Unhandled: {args.ExceptionObject}");
            _hw?.Dispose();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write($"UI unhandled: {args.Exception}");
            _hw?.Dispose();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _hw?.Dispose();
        SessionEnding += (_, _) => _hw?.Dispose();

        ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica, updateAccent: true);

        _hw = new HardwareService();
        _hw.Start();
        _ = new MainWindow(_hw);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hw?.Dispose();
        AppLog.Write("Exited");
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
