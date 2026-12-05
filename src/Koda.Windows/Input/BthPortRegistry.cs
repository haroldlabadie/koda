using Microsoft.Win32;
using Koda.Core.Diagnostics;

namespace Koda.Windows.Input;

public static class BthPortRegistry
{
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Services\BthPort\Parameters";

    public static bool JustConfigured { get; private set; }

    public static bool IsConfigured()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath, false);
            if (key == null) return false;
            return key.GetValue("EtwLogSensitiveData") is int s && s == 1
                && key.GetValue("MaxEtwBytes") is int m && m >= 1024
                && key.GetValue("EtwDropLargeEvents") is int d && d == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool EnsureConfigured()
    {
        if (IsConfigured()) return true;
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(KeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree);
            if (key == null) return false;
            key.SetValue("EtwLogSensitiveData", 1, RegistryValueKind.DWord);
            key.SetValue("MaxEtwBytes", 1024, RegistryValueKind.DWord);
            key.SetValue("EtwDropLargeEvents", 0, RegistryValueKind.DWord);
            key.Flush();
            JustConfigured = true;
            KodaLog.Info("BthPort", "Configured BthPort ETW registry parameters (takes full effect after Bluetooth restart or reboot)");
            return true;
        }
        catch (Exception ex)
        {
            KodaLog.Warn("BthPort", $"Could not configure BthPort registry: {ex.Message}");
            return false;
        }
    }
}
