using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PDM.Updater;

namespace PDM.UpdateLauncher;

/// <summary>
/// Applies a staged PDM update, then relaunches the app. Windows cannot overwrite a running
/// executable, so the main app stages a verified update package (a .zip of the new files) and
/// spawns this helper, which:
///   1. waits for the main process to exit,
///   2. extracts the package to a staging folder, then swaps each file into place by moving the old
///      one aside (see <see cref="UpdateApplier"/>), which works even for files other processes
///      still have loaded, such as the native host the browser keeps running,
///   3. on failure, moves every replaced file back,
///   4. records the outcome for the app (<see cref="UpdateOutcomeFile"/>) and relaunches it, so the
///      app tells the user what happened instead of silently showing the old version.
///
/// The staged package's integrity (size + SHA-256 + signed manifest) is verified by the app's
/// UpdateService before this launcher ever runs, so this process only does the file swap.
///
/// Usage:
///   pdm-update --package "C:\...\staged.zip" --install-dir "C:\...\PDM" --exe "PDM.exe" --wait-pid 1234 [--version 1.5.4]
/// </summary>
internal static class Program
{
    // LOAD_LIBRARY_SEARCH_DEFAULT_DIRS — keep the native DLL search path off the current directory.
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    private static int Main(string[] args)
    {
        // M2: this launcher is copied to %TEMP% and executed from there — a writable location where
        // a malicious DLL could be planted for search-order hijacking. Harden the loader before any
        // native dependency resolves.
        try { SetDllDirectoryW(string.Empty); SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs); }
        catch { /* best-effort */ }

        // Register an unhandled-exception handler FIRST so any crash below still writes
        // a diagnostic file to the user's Desktop. Historically the launcher would die
        // silently before Main() even ran (missing .dll next to the temp-copied exe),
        // leaving users with a closed app and no idea why.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log($"FATAL: {e.ExceptionObject}");
            WriteDesktopFailure(e.ExceptionObject as Exception);
        };

        Log("---- launcher started ----");
        Log($"processPath={Environment.ProcessPath} pid={Environment.ProcessId}");
        Log($"args=[{string.Join(" ", args)}]");

        var options = Options.Parse(args);
        if (options is null)
        {
            Console.Error.WriteLine(
                "Usage: pdm-update --package <zip> --install-dir <dir> --exe <name> [--wait-pid <pid>]");
            Log("Missing required args; aborting.");
            return 2;
        }

        Log($"package={options.Package}");
        Log($"installDir={options.InstallDir}");
        Log($"exe={options.Exe}");
        Log($"waitPid={options.WaitPid?.ToString() ?? "(none)"}");

        string? version = options.Version ?? VersionFromPackageName(options.Package);
        Log($"version={version ?? "(unknown)"}");

        if (!File.Exists(options.Package))
        {
            Log($"Staged package not found at {options.Package}; aborting.");
            ReportOutcome(false, version, "The downloaded update was missing when PDM restarted to install it.");
            RelaunchApp(options);
            return 3;
        }

        WaitForProcessExit(options.WaitPid);
        LogOtherInstances(options);

        // Launchers before 1.5.4 copied the whole install to "<install>.backup" and left it behind
        // after a failed update (tens of MB). The swap below does not need it.
        TryDelete(options.InstallDir.TrimEnd('\\', '/') + ".backup");

        try
        {
            UpdateApplier.Apply(options.Package, options.InstallDir, Log);
        }
        catch (Exception ex)
        {
            Log($"Update failed: {ex.GetType().Name}: {ex.Message}. The previous version was kept.");
            ReportOutcome(false, version, Describe(ex));
            RelaunchApp(options);
            return 1;
        }

        TryDeleteFile(options.Package);
        ReportOutcome(true, version, null);
        Log("Update applied successfully.");
        RelaunchApp(options);
        return 0;
    }

    /// <summary>Hands the outcome to the app being relaunched, which shows it to the user.</summary>
    private static void ReportOutcome(bool succeeded, string? version, string? error)
    {
        try
        {
            UpdateOutcomeFile.Write(UpdateOutcomeFile.DefaultPath,
                new UpdateOutcome(succeeded, version, error, DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            Log($"Could not record the update outcome: {ex.Message}");
        }
    }

    /// <summary>A plain-language reason for the user; the technical detail stays in update.log.</summary>
    private static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException =>
            "PDM is not allowed to change files in its install folder.",
        IOException io when io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) =>
            "A file PDM needed to replace is locked by another program.",
        IOException io when io.HResult == unchecked((int)0x80070070) =>
            "There is not enough free disk space.",
        InvalidDataException =>
            "The downloaded update was damaged.",
        _ => ex.Message
    };

    /// <summary>The staged package is named like <c>pdm-Stable-1.5.4.zip</c>.</summary>
    private static string? VersionFromPackageName(string package)
    {
        Match m = Regex.Match(Path.GetFileName(package), @"(\d+\.\d+\.\d+(?:\.\d+)?)");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// Notes other PDM processes still running from the install folder (for example one the native host
    /// started in the background for a browser capture while the app was closing). The swap still
    /// succeeds because their files are moved aside, but they keep running the old version.
    /// </summary>
    private static void LogOtherInstances(Options options)
    {
        try
        {
            string exePath = Path.GetFullPath(Path.Combine(options.InstallDir, options.Exe));
            foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(options.Exe)))
            {
                using (p)
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch (Exception) { }
                    if (path is not null && string.Equals(Path.GetFullPath(path), exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        Log($"Another PDM instance (pid {p.Id}) is still running from the install folder.");
                    }
                }
            }
        }
        catch (Exception)
        {
            // Diagnostics only.
        }
    }

    private static void WaitForProcessExit(int? pid)
    {
        if (pid is not { } id)
        {
            // No PID supplied: give the app a moment to release file locks.
            Thread.Sleep(1500);
            return;
        }

        try
        {
            using Process proc = Process.GetProcessById(id);
            Log($"Waiting for pid {id} to exit...");
            if (!proc.WaitForExit(30_000))
            {
                Log("Main process did not exit within 30s; proceeding cautiously.");
            }
            else
            {
                Log($"pid {id} exited.");
            }
        }
        catch (ArgumentException)
        {
            // Process already exited — good.
            Log($"pid {id} already gone.");
        }

        // A brief settle delay so the OS fully releases handles.
        Thread.Sleep(500);
    }

    private static void RelaunchApp(Options options)
    {
        string exePath = Path.Combine(options.InstallDir, options.Exe);
        if (!File.Exists(exePath))
        {
            Log($"Cannot relaunch; {exePath} not found.");
            WriteDesktopFailure(new FileNotFoundException("Relaunch target missing", exePath));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            Log($"Relaunched {exePath}");
        }
        catch (Exception ex)
        {
            Log($"Relaunch failed: {ex.Message}");
            WriteDesktopFailure(ex);
        }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) { Log($"Cleanup of {dir} failed: {ex.Message}"); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log($"Cleanup of {path} failed: {ex.Message}"); }
    }

    private static string LogFilePath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PerfectDownloadManager", "logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "update.log");
        }
    }

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(LogFilePath,
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never crash the updater.
        }

        Console.WriteLine(message);
    }

    /// <summary>
    /// Drops a plain-text notice on the user's Desktop so a silent update failure never
    /// leaves them without recourse. Points them at the detailed log for diagnostics.
    /// </summary>
    private static void WriteDesktopFailure(Exception? ex)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string notice = Path.Combine(desktop, "PDM-update-failed.txt");
            string logHint = string.Empty;
            try { logHint = LogFilePath; } catch { }
            string body =
                $"Perfect Download Manager could not apply the update.{Environment.NewLine}{Environment.NewLine}" +
                $"When: {DateTimeOffset.Now:F}{Environment.NewLine}" +
                $"Error: {ex?.GetType().Name}: {ex?.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"Full log: {logHint}{Environment.NewLine}{Environment.NewLine}" +
                "Please reinstall PDM from https://perfectdownloadmanager.com/#download " +
                "and attach the log above when reporting this.";
            File.WriteAllText(notice, body);
        }
        catch
        {
            // Never let the failure notice itself fail.
        }
    }

    private sealed class Options
    {
        public required string Package { get; init; }
        public required string InstallDir { get; init; }
        public required string Exe { get; init; }
        public int? WaitPid { get; init; }
        public string? Version { get; init; }

        public static Options? Parse(string[] args)
        {
            string? package = null, installDir = null, exe = "PDM.exe", version = null;
            int? pid = null;

            for (int i = 0; i < args.Length - 1; i++)
            {
                switch (args[i])
                {
                    case "--package": package = args[++i]; break;
                    case "--install-dir": installDir = args[++i]; break;
                    case "--exe": exe = args[++i]; break;
                    case "--wait-pid" when int.TryParse(args[i + 1], out int p): pid = p; i++; break;
                    case "--version": version = args[++i]; break;
                }
            }

            if (string.IsNullOrWhiteSpace(package) || string.IsNullOrWhiteSpace(installDir))
            {
                return null;
            }

            return new Options { Package = package, InstallDir = installDir, Exe = exe!, WaitPid = pid, Version = version };
        }
    }
}
