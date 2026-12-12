using System.Diagnostics;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Koda.Core.Diagnostics;

namespace Koda.Windows.Integration;

public static class StartupRegistry
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Koda";
    private const string TaskName = "KodaAutoStart";
    private const int TimeoutExitCode = int.MinValue;
    private const int StartFailedExitCode = int.MinValue + 1;

    private enum TaskQueryResult
    {
        Found,
        NotFound,
        Failed
    }

    public static bool IsEnabled()
    {
        if (QueryScheduledTask() == TaskQueryResult.Found) return true;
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
        try
        {
            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;

                string xmlPath = Path.Combine(Path.GetTempPath(), $"koda-startup-{Guid.NewGuid():N}.xml");
                try
                {
                    File.WriteAllText(xmlPath, BuildTaskXml(exe), Encoding.Unicode);
                    int code = RunSchtasks($"/Create /F /TN \"{TaskName}\" /XML \"{xmlPath}\"");
                    if (code == 0)
                    {
                        // Clean up legacy HKCU Run entry only after the elevated logon task is registered.
                        RemoveLegacyRunValue();
                        KodaLog.Info("Startup", $"Registered elevated logon task '{TaskName}'");
                        return true;
                    }
                    KodaLog.Warn("Startup", $"schtasks /Create failed with exit code {code}");
                    return false;
                }
                finally
                {
                    try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
                }
            }
            else
            {
                int code = RunSchtasks($"/Delete /F /TN \"{TaskName}\"");
                if (code == 0)
                {
                    RemoveLegacyRunValue();
                    return true;
                }
                if (code is TimeoutExitCode or StartFailedExitCode)
                {
                    KodaLog.Warn("Startup", $"schtasks /Delete failed ({code})");
                    return false;
                }
                if (QueryScheduledTask() == TaskQueryResult.NotFound)
                {
                    RemoveLegacyRunValue();
                    return true;
                }
                KodaLog.Warn("Startup", $"schtasks /Delete failed with exit code {code}");
                return false;
            }
        }
        catch (Exception ex)
        {
            KodaLog.Warn("Startup", $"Failed to update startup task: {ex.Message}");
            return false;
        }
    }

    internal static string BuildTaskXml(string exePath)
    {
        string rawUser = string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
        string userId = SecurityElement.Escape(rawUser) ?? string.Empty;
        string escapedExe = SecurityElement.Escape(exePath) ?? string.Empty;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{userId}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{userId}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static TaskQueryResult QueryScheduledTask()
    {
        try
        {
            int code = RunSchtasks($"/Query /TN \"{TaskName}\"");
            if (code == 0) return TaskQueryResult.Found;
            if (code is TimeoutExitCode or StartFailedExitCode) return TaskQueryResult.Failed;
            return TaskQueryResult.NotFound;
        }
        catch
        {
            return TaskQueryResult.Failed;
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
        string schtasksPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = schtasksPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (proc == null) return StartFailedExitCode;
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(1000); } catch { }
            return TimeoutExitCode;
        }
        return proc.ExitCode;
    }
}
