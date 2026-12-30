using System.Text;
using PDM.Core.Util;

namespace PDM.App.AiApps;

/// <summary>What an AI app may ask for, and what always needs the user's yes.</summary>
public static class AiAppRules
{
    private const int MaxLinkLength = 4096;
    private const int MaxTextLength = 200;

    // Files Windows runs, installs or hands to a script engine when they are opened, and files that can
    // carry such a program past the user (disk images, macro documents).
    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".accde", ".ade", ".adp", ".app", ".appinstaller", ".application", ".appref-ms", ".appx", ".appxbundle",
        ".bat", ".cab", ".chm", ".cmd", ".com", ".cpl", ".diagcab", ".dll", ".docm", ".dotm", ".drv", ".exe",
        ".gadget", ".hta", ".img", ".inf", ".ins", ".iso", ".jar", ".jnlp", ".job", ".js", ".jse", ".library-ms",
        ".lnk", ".mde", ".msc", ".msi", ".msix", ".msixbundle", ".msp", ".mst", ".ocx", ".pif", ".potm", ".ppam",
        ".ppsm", ".pptm", ".ps1", ".ps1xml", ".psd1", ".psm1", ".py", ".pyc", ".pyw", ".pyz", ".rb", ".rdp", ".reg",
        ".scf", ".scr", ".sct", ".search-ms", ".settingcontent-ms", ".sh", ".sys", ".url", ".vb", ".vbe", ".vbs",
        ".vhd", ".vhdx", ".website", ".wsc", ".wsf", ".wsh", ".xlam", ".xll", ".xlsm", ".xltm"
    };

    /// <summary>
    /// True for programs, scripts and files whose name starts with a dot (tools read those as settings).
    /// PDM asks about them every time, whatever the user allowed.
    /// </summary>
    public static bool IsProgram(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        string name = fileName.TrimEnd('.', ' '); // Windows drops these when it saves
        return name.StartsWith('.') || ProgramExtensions.Contains(Path.GetExtension(name));
    }

    public static bool TryParseLink(string? text, out Uri link)
    {
        link = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLinkLength ||
            !Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
        {
            return false;
        }

        link = uri;
        return true;
    }

    /// <summary>Reads a SHA-256 written as hex, with or without "sha256:" before it.</summary>
    /// <returns>False when <paramref name="text"/> is something else. An empty text is no checksum.</returns>
    public static bool TryParseSha256(string? text, out string? sha256)
    {
        sha256 = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        string hex = text.Trim();
        if (hex.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            hex = hex[7..];
        }

        if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        sha256 = hex.ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// Reads a folder an AI app named. Only a full path on a drive counts: merely looking at a path on
    /// another computer (\\server\share) sends that computer the user's Windows sign-in. Folders that
    /// Windows and programs keep their own files in are refused even if the user would say yes.
    /// </summary>
    public static bool TryResolveFolder(string text, out string folder)
    {
        folder = string.Empty;
        string path = text.Trim();
        if (path.Length is < 3 or > 200 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.AsSpan(2).ContainsAny(":*?\"<>|") || path.Any(char.IsControl))
        {
            return false;
        }

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (IsInside(full, Path.GetTempPath()) || !SystemFolders().Any(system => IsInside(full, system)))
        {
            folder = full;
            return true;
        }

        return false;
    }

    private static IEnumerable<string> SystemFolders() => new[]
        {
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData
        }
        .Select(Environment.GetFolderPath)
        .Where(path => path.Length > 0);

    /// <summary>True when <paramref name="folder"/> is <paramref name="root"/> or below it.</summary>
    public static bool IsInside(string folder, string root)
    {
        return WithSeparator(folder).StartsWith(WithSeparator(root), StringComparison.OrdinalIgnoreCase);

        // A drive (D:\) already ends in one.
        static string WithSeparator(string path)
        {
            string full = Path.GetFullPath(path);
            return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        }
    }

    /// <summary>
    /// True when a part of the path starts with a dot. Tools keep settings and hooks there (.git, .vscode),
    /// and a plain-looking file can make them run something.
    /// </summary>
    public static bool HasHiddenPart(string folder) =>
        folder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.StartsWith('.'));

    /// <summary>
    /// Makes text from the internet safe to pass on: one line, no control or invisible characters, limited
    /// length.
    /// </summary>
    public static string Clean(string text)
    {
        var clean = new StringBuilder(Math.Min(text.Length, MaxTextLength));
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (clean.Length >= MaxTextLength)
            {
                clean.Append('…');
                break;
            }

            if (Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator))
            {
                clean.Append(rune);
            }
        }

        return clean.ToString();
    }

    /// <summary>The name a file is saved under, cleaned the same way so the user sees what they get.</summary>
    public static string FileName(string? wanted, string suggested) =>
        FileNameResolver.Sanitize(Clean(string.IsNullOrWhiteSpace(wanted) ? suggested : Path.GetFileName(wanted.Trim())));
}
