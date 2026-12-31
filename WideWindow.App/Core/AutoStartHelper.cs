using Microsoft.Win32;
using WideWindow.Diagnostics;

namespace WideWindow.Core;

public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LooongWindow";
    private const string LegacyValueName = "WideWindow";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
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
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null) return false;

            // Always clean legacy WideWindow entry to avoid duplicate startup
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                key.SetValue(ValueName, $"\"{exe}\" --autostart");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            DebugLogger.Log("AutoStart", $"Set autostart = {enabled}");
            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("AutoStart", $"Failed to update autostart: {ex.Message}");
            return false;
        }
    }
}
