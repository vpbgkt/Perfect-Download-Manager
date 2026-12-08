using System.IO.Compression;
using PDM.Updater;

namespace PDM.UpdateLauncher;

/// <summary>
/// The testable core of the update swap, kept free of process/relaunch concerns.
///
/// <para>An update is applied in two phases so the install folder is never left half-updated:</para>
/// <list type="number">
///   <item><b>Extract</b> the whole package into a staging folder next to the install folder. A bad
///         package fails here, before the install folder is touched.</item>
///   <item><b>Swap</b> each staged file into place with <see cref="InstallSwap.Replace"/>, which moves
///         the old file aside first. Renaming works even for a file a running process has loaded
///         (the browser's native host, a DLL held by a stray PDM instance), which is exactly what
///         overwriting could not do. If any swap fails, every swap made so far is reversed by
///         renaming the old files back, which is equally immune to locks.</item>
/// </list>
/// A package file named <c>X.pdm-new</c> is installed as <c>X</c> (see
/// <see cref="InstallSwap.PendingSuffix"/>).
/// </summary>
public static class UpdateApplier
{
    /// <summary>Staging folder used while applying an update to <paramref name="installDir"/>.</summary>
    public static string StagingDirFor(string installDir) => installDir.TrimEnd('\\', '/') + ".staging";

    /// <summary>
    /// Installs <paramref name="package"/> over <paramref name="installDir"/>, all or nothing. Throws
    /// when the update could not be applied, after restoring every file it had replaced.
    /// </summary>
    /// <param name="package">The verified update zip.</param>
    /// <param name="installDir">The PDM install folder.</param>
    /// <param name="log">Receives progress and rollback notes.</param>
    /// <returns>How many files were installed.</returns>
    public static int Apply(string package, string installDir, Action<string>? log = null)
    {
        string staging = StagingDirFor(installDir);
        DeleteDirectory(staging);
        ExtractTo(package, staging);

        var swapped = new List<(string Destination, string? Aside)>();
        try
        {
            foreach (string staged in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(staging, staged);
                if (relative.EndsWith(InstallSwap.PendingSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    relative = relative[..^InstallSwap.PendingSuffix.Length];
                }

                string destination = Path.Combine(installDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                string? aside = InstallSwap.Replace(staged, destination);
                swapped.Add((destination, aside));
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"Swap failed ({ex.Message}); restoring {swapped.Count} replaced file(s).");
            for (int i = swapped.Count - 1; i >= 0; i--)
            {
                try
                {
                    InstallSwap.Undo(swapped[i].Destination, swapped[i].Aside);
                }
                catch (Exception undo)
                {
                    log?.Invoke($"Could not restore {swapped[i].Destination}: {undo.Message}");
                }
            }

            DeleteDirectory(staging);
            throw;
        }

        DeleteDirectory(staging);

        // The replaced files are no longer needed. Ones still in use (typically the browser's native
        // host) cannot be deleted yet; the app removes them on a later start.
        int removed = InstallSwap.CleanupAsides(installDir);
        int pending = swapped.Count(s => s.Aside is not null) - removed;
        log?.Invoke($"Installed {swapped.Count} file(s); {Math.Max(0, pending)} replaced file(s) still in use, removed later.");
        return swapped.Count;
    }

    /// <summary>
    /// Extracts <paramref name="package"/> into a fresh <paramref name="destination"/>, refusing any
    /// entry that would land outside it (zip-slip protection).
    /// </summary>
    public static void ExtractTo(string package, string destination)
    {
        string root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);

        using ZipArchive archive = ZipFile.OpenRead(package);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Unsafe path in update package: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>Deletes a directory tree if it exists; failures are ignored (best-effort cleanup).</summary>
    public static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
