using Microsoft.Win32;

namespace GhostStage.Core;

/// <summary>
/// Manages per-user Windows startup entry (HKCU\...\Run) without requiring admin rights.
/// </summary>
internal static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GhostStage";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static (bool ok, bool enabled, string message) SetEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe))
                    return (false, false, "Cannot resolve executable path.");
                key.SetValue(ValueName, $"\"{exe}\"");
                ActivityLog.Record("System", "autostart_on", true, exe);
                return (true, true, "已开启开机自启。");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                ActivityLog.Record("System", "autostart_off", true, "Removed from HKCU Run");
                return (true, false, "已关闭开机自启。");
            }
        }
        catch (Exception ex)
        {
            return (false, IsEnabled(), ex.Message);
        }
    }
}
