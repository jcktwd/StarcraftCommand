using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace StarcraftCommand.Services;

/// <summary>
/// Manages an elevated logon Scheduled Task via the Windows Task Scheduler COM API (in-memory, no temp files)
/// so the app can start with Windows without a UAC prompt.
/// (Standard Startup folder / Run registry entries are ignored by Windows for requireAdministrator apps.)
/// </summary>
public static class StartupTask
{
    public const string TaskName = "StarcraftCommand";
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;

    public static string CurrentExePath =>
        Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "StarcraftCommand.exe");

    public static bool IsEnabled()
    {
        return WithRootFolder(folder =>
        {
            try
            {
                _ = folder.GetTask(TaskName);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (COMException)
            {
                return false;
            }
        });
    }

    public static void SetEnabled(bool enabled)
    {
        WithRootFolder(folder =>
        {
            if (!enabled)
            {
                try { folder.DeleteTask(TaskName, 0); }
                catch (FileNotFoundException) { }
                AppLog.Write("Startup task removed");
                return true;
            }

            var exePath = CurrentExePath;
            var userId = WindowsIdentity.GetCurrent().Name;
            var xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Triggers>
                    <LogonTrigger>
                      <Enabled>true</Enabled>
                      <UserId>{SecurityElement.Escape(userId)}</UserId>
                    </LogonTrigger>
                  </Triggers>
                  <Principals>
                    <Principal id="Author">
                      <UserId>{SecurityElement.Escape(userId)}</UserId>
                      <LogonType>InteractiveToken</LogonType>
                      <RunLevel>HighestAvailable</RunLevel>
                    </Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Enabled>true</Enabled>
                  </Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>{SecurityElement.Escape(exePath)}</Command>
                    </Exec>
                  </Actions>
                </Task>
                """;

            folder.RegisterTask(TaskName, xml, TaskCreateOrUpdate, null, null, TaskLogonInteractiveToken, null);
            AppLog.Write($"Startup task registered for {exePath}");
            return true;
        });
    }

    private static T WithRootFolder<T>(Func<dynamic, T> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Windows Task Scheduler COM service unavailable");
        dynamic service = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Could not create Schedule.Service instance");
        dynamic? folder = null;
        try
        {
            service.Connect();
            folder = service.GetFolder("\\");
            return action(folder);
        }
        finally
        {
            if (folder is not null && Marshal.IsComObject(folder)) Marshal.FinalReleaseComObject(folder);
            if (Marshal.IsComObject(service)) Marshal.FinalReleaseComObject(service);
        }
    }
}
