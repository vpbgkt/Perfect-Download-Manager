namespace PDM.Core.Util;

/// <summary>
/// Marks a downloaded file as coming from the internet, as browsers do. Windows then checks a program
/// before running it, and Office opens a document in Protected View.
/// </summary>
public static class InternetMark
{
    private const string Stream = ":Zone.Identifier";

    /// <summary>
    /// Marks <paramref name="path"/>. Does nothing for files from this PC or a computer named without a
    /// domain (http://nas/), or where the drive cannot hold the mark (FAT32, exFAT, some network drives).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="source">Where it came from. Only the site is written: links can hold private codes.</param>
    public static void Apply(string path, string source)
    {
        if (!OperatingSystem.IsWindows() ||
            !Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) || uri.IsLoopback ||
            (uri.HostNameType == UriHostNameType.Dns && !uri.IdnHost.Contains('.')))
        {
            return;
        }

        try
        {
            File.WriteAllText(path + Stream,
                $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl={uri.Scheme}://{uri.IdnHost}/\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The mark is extra protection. Failing to write it must not fail a finished download.
        }
    }
}
