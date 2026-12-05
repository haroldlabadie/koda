using System.Diagnostics;
using Microsoft.Win32;
using Koda.Core.Diagnostics;

namespace Koda.Windows.Integration;

public static class StartupRegistry
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Koda";
    private const string TaskName = "KodaAutoStart";

    public static bool IsEnabled()
    {
        if (HasScheduledTask()) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        // Clean up legacy HKCU Run entry (Windows UAC silently skips elevated apps in HKCU Run)
        RemoveLegacyRunValue();

        try
        {
            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                string tr = $"\\\"{exe}\\\" --minimized";
                int code = RunSchtasks($"/Create /F /TN \"{TaskName}\" /TR \"{tr}\" /SC ONLOGON /RL HIGHEST");
                if (code == 0)
                {
                    KodaLog.Info("Startup", $"Registered elevated logon task '{TaskName}'");
                    return true;
                }
                KodaLog.Warn("Startup", $"schtasks /Create failed with exit code {code}");
                return false;
            }
            else
            {
                int code = RunSchtasks($"/Delete /F /TN \"{TaskName}\"");
                if (code != 0 && HasScheduledTask())
                {
                    KodaLog.Warn("Startup", $"schtasks /Delete failed with exit code {code}");
                    return false;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            KodaLog.Warn("Startup", $"Failed to update startup task: {ex.Message}");
            return false;
        }
    }

    private static bool HasScheduledTask()
    {
        try
        {
            return RunSchtasks($"/Query /TN \"{TaskName}\"") == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveLegacyRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static int RunSchtasks(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc == null) return -1;
        proc.WaitForExit(5000);
        return proc.HasExited ? proc.ExitCode : -1;
    }
}
