using Microsoft.Win32;
using WideWindow.Diagnostics;

namespace WideWindow.Core;

public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LooongWindow";
    private const string LegacyValueName = "LooongWindowUltraSmooth";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(val)) return false;
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            string trimmed = val.Trim();
            if (trimmed.StartsWith('"'))
            {
                int endQuote = trimmed.IndexOf('"', 1);
                string quotedPath = endQuote > 1 ? trimmed[1..endQuote] : trimmed.Trim('"');
                return string.Equals(quotedPath, exe, StringComparison.OrdinalIgnoreCase);
            }
            int spaceIdx = trimmed.IndexOf(' ');
            string unquotedPath = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
            return string.Equals(unquotedPath, exe, StringComparison.OrdinalIgnoreCase);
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

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                key.SetValue(ValueName, $"\"{exe}\" --autostart");
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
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
