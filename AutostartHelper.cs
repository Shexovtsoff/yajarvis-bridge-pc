using Microsoft.Win32;

namespace YajarvisHub;

public static class AutostartHelper
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "YajarvisHub";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            var val = key?.GetValue(ValueName)?.ToString() ?? "";
            var exe = Environment.ProcessPath ?? "";
            return !string.IsNullOrEmpty(val) && !string.IsNullOrEmpty(exe) &&
                   val.Contains(exe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static (bool ok, bool enabled, string error) SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? "";
                key.SetValue(ValueName, $"\"{exe}\" --no-panel");
                return (true, true, "");
            }
            key.DeleteValue(ValueName, false);
            return (true, false, "");
        }
        catch (Exception ex)
        {
            return (false, IsEnabled(), ex.Message);
        }
    }
}
