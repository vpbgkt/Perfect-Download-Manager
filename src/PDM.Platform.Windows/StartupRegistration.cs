using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace PDM.Platform.Windows;

/// <summary>Starts PDM with Windows, for this user only. Shown and switchable in Windows' own Startup apps list.</summary>
[SupportedOSPlatform("windows")]
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Perfect Download Manager";

    /// <summary>Adds, corrects or removes the entry for the running program.</summary>
    /// <param name="enabled">Whether PDM should start with Windows.</param>
    /// <param name="arguments">Passed to PDM when Windows starts it.</param>
    public static void Set(bool enabled, string arguments)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null)
            {
                return;
            }

            string? wanted = enabled ? $"\"{Environment.ProcessPath}\" {arguments}" : null;
            string? current = key.GetValue(ValueName) as string;
            if (wanted == current)
            {
                return;
            }

            if (wanted is null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(ValueName, wanted, RegistryValueKind.String);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            // Managed PCs can lock this key. PDM then only runs when the user opens it.
        }
    }
}
