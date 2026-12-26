using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PDM.Platform.Windows;

/// <summary>
/// Edits the user's Path in the registry. Not with Environment.SetEnvironmentVariable: that writes the
/// expanded text back and so turns entries such as %USERPROFILE%\bin into fixed folders.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUserPath(string key = "Environment") : IUserPath
{
    private const string ValueName = "Path";

    public void Add(string folder) => Change(folder, add: true);

    public void Remove(string folder) => Change(folder, add: false);

    private void Change(string folder, bool add)
    {
        using RegistryKey registry = Registry.CurrentUser.CreateSubKey(key, writable: true);
        string current = registry.GetValue(ValueName, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        string[] others = current.Split(';')
            .Where(entry => !string.Equals(entry.Trim().TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        bool present = others.Length < current.Split(';').Length;
        if (present == add)
        {
            return;
        }

        string changed = add ? (current.Length == 0 ? folder : current.TrimEnd(';') + ";" + folder) : string.Join(';', others);
        registry.SetValue(ValueName, changed,
            current.Length == 0 ? RegistryValueKind.ExpandString : registry.GetValueKind(ValueName));

        // Tells Explorer, so terminals opened from now on see it.
        SendMessageTimeout(0xffff, 0x001A, 0, "Environment", 0x0002, 1000, out _);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(
        nint window, uint message, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);
}
