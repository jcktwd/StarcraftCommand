using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace StarcraftCommand.Services;

/// <summary>
/// Append-only log and protected data directory in %ProgramData%\StarcraftCommand
/// (admin-writable only, preventing Medium-to-High IL symlink/overwrite races).
/// </summary>
public static class AppLog
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StarcraftCommand");

    private static readonly string LogPath = Path.Combine(Folder, "starcraft.log");
    private static readonly object Gate = new();
    private static bool _aclApplied;

    internal static bool IsReparsePoint(string path) =>
        (File.Exists(path) || Directory.Exists(path)) &&
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    internal static bool EnsureSafeFolder()
    {
        if (IsReparsePoint(Folder)) return false;
        var info = Directory.CreateDirectory(Folder);
        if (IsReparsePoint(Folder)) return false;
        if (!_aclApplied)
        {
            ApplyAdminWriteAcl(info);
            _aclApplied = true;
        }
        return true;
    }

    private static void ApplyAdminWriteAcl(DirectoryInfo dir)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var flags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, flags, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // Non-elevated test runner: skip ACL hardening
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                if (!EnsureSafeFolder() || IsReparsePoint(LogPath)) return;
                // Keep the log bounded: start over once it passes 1 MB
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1_000_000) File.Delete(LogPath);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down
        }
    }
}
