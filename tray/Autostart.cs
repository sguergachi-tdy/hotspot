using Microsoft.Win32;

namespace Hotspot.Tray;

/// <summary>
/// "Start at sign-in" via the per-user Run key (no admin needed). Enabled automatically the first
/// time the tray runs; after that the user's choice is respected.
/// </summary>
internal static class Autostart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsKeyPath = @"Software\Hotspot";
    private const string ValueName = "Hotspot";
    private const string InitializedValue = "AutostartInitialized";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    /// <summary>Whether the tray is registered to start at sign-in.</summary>
    public static bool Enabled
    {
        get
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return run?.GetValue(ValueName) is string;
        }
        set
        {
            using RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (value) run.SetValue(ValueName, Command);
            else run.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>
    /// First run: turn autostart on. Later runs: if enabled, refresh the path in case the app was moved.
    /// Failures are logged; autostart is a convenience and must never stop the tray.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            using RegistryKey settings = Registry.CurrentUser.CreateSubKey(SettingsKeyPath);
            if (settings.GetValue(InitializedValue) is null)
            {
                Enabled = true;
                settings.SetValue(InitializedValue, 1);
            }
            else if (Enabled)
            {
                Enabled = true;
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            TrayLog.Write($"autostart setup failed: {e.Message}");
        }
    }

    /// <summary>Removes this installation's sign-in command on uninstall, leaving another copy's registration untouched.</summary>
    public static void RemoveIfOwned()
    {
        try
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (run is not null && string.Equals(run.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase))
                run.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            TrayLog.Write($"autostart uninstall cleanup failed: {e.Message}");
        }
    }
}
