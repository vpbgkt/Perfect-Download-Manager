using System.Diagnostics;
using System.IO.Compression;
using PDM.Updater;

namespace PDM.UpdateLauncher.Tests;

/// <summary>
/// The update swap. The cases that matter in the field: a file another process has loaded (the
/// browser keeps the native host running) must still be replaced, and when a file truly cannot be
/// replaced the install must come back exactly as it was, never half-updated.
/// </summary>
public sealed class UpdateApplierTests : IDisposable
{
    private readonly string _root;

    public UpdateApplierTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdm-upd", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    private string MakeZip(string name, Dictionary<string, string> entries)
    {
        string zipPath = Path.Combine(_root, name);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach ((string entryName, string content) in entries)
        {
            ZipArchiveEntry e = zip.CreateEntry(entryName);
            using var writer = new StreamWriter(e.Open());
            writer.Write(content);
        }

        return zipPath;
    }

    private string MakeInstall(string name, Dictionary<string, string> files)
    {
        string install = Path.Combine(_root, name);
        foreach ((string file, string content) in files)
        {
            string path = Path.Combine(install, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return install;
    }

    private static string Read(string install, string file) => File.ReadAllText(Path.Combine(install, file));

    private static string[] Leftovers(string install) =>
        Directory.GetFiles(install, "*" + InstallSwap.AsideMarker + "*", SearchOption.AllDirectories);

    /// <summary>
    /// Opens a file the way Windows holds a running exe or loaded DLL: nobody may write it, but it may
    /// be renamed (FILE_SHARE_DELETE).
    /// </summary>
    private static FileStream HoldLikeARunningImage(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    [Fact]
    public void Apply_ReplacesAndAddsFiles_AndKeepsTheRest()
    {
        string install = MakeInstall("install", new() { ["PDM.exe"] = "OLD", ["keep.txt"] = "KEEP" });
        string zip = MakeZip("update.zip", new() { ["PDM.exe"] = "NEW", ["lib/new.dll"] = "DLL" });

        int installed = UpdateApplier.Apply(zip, install);

        Assert.Equal(2, installed);
        Assert.Equal("NEW", Read(install, "PDM.exe"));
        Assert.Equal("KEEP", Read(install, "keep.txt"));
        Assert.Equal("DLL", Read(install, Path.Combine("lib", "new.dll")));
        Assert.Empty(Leftovers(install));
        Assert.False(Directory.Exists(UpdateApplier.StagingDirFor(install)));
    }

    /// <summary>
    /// Puts a real executable at <paramref name="path"/> and runs it, so the file is held exactly as the
    /// browser holds the native host: it cannot be overwritten or deleted, only renamed. (ping.exe is
    /// just a convenient program that stays running for a while.)
    /// </summary>
    private static Process RunAsImage(string path)
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), path, overwrite: true);
        var psi = new ProcessStartInfo(path, "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        return Process.Start(psi)!;
    }

    private static void Stop(Process process)
    {
        try { process.Kill(); process.WaitForExit(5000); } catch (InvalidOperationException) { }
        process.Dispose();
    }

    [Fact]
    public void Apply_ReplacesAnExecutableThatIsRunning()
    {
        // The bug this fixes: the browser keeps pdm-native-host.exe running, overwriting it failed,
        // and every update rolled back to the old version.
        string install = MakeInstall("running", new() { ["PDM.exe"] = "OLD" });
        string host = Path.Combine(install, "pdm-native-host.exe");
        Process running = RunAsImage(host);
        try
        {
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(host, "overwrite")); // the old failure mode
            string zip = MakeZip("update.zip", new() { ["PDM.exe"] = "NEW", ["pdm-native-host.exe"] = "NEW-HOST" });

            UpdateApplier.Apply(zip, install);

            Assert.Equal("NEW", Read(install, "PDM.exe"));
            Assert.Equal("NEW-HOST", Read(install, "pdm-native-host.exe"));
            Assert.False(running.HasExited, "the running host is not disturbed");
            Assert.Single(Leftovers(install)); // its old image, still in use, so not deletable yet
        }
        finally
        {
            Stop(running);
        }

        // Once the process is gone the leftover goes too.
        Assert.Equal(1, InstallSwap.CleanupAsides(install));
        Assert.Empty(Leftovers(install));
    }

    [Fact]
    public void Apply_WhenAFileCannotBeReplaced_RestoresEveryFileItHadReplaced()
    {
        string install = MakeInstall("locked", new()
        {
            ["a.dll"] = "OLD-A",
            ["b.dll"] = "OLD-B",
            ["z.exe"] = "OLD-Z"
        });
        string zip = MakeZip("update.zip", new()
        {
            ["a.dll"] = "NEW-A",
            ["b.dll"] = "NEW-B",
            ["c.dll"] = "NEW-C",
            ["z.exe"] = "NEW-Z"
        });

        // Held without FILE_SHARE_DELETE: it cannot even be renamed, so the update must not apply.
        using (new FileStream(Path.Combine(install, "z.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => UpdateApplier.Apply(zip, install));
        }

        Assert.Equal("OLD-A", Read(install, "a.dll"));
        Assert.Equal("OLD-B", Read(install, "b.dll"));
        Assert.Equal("OLD-Z", Read(install, "z.exe"));
        Assert.False(File.Exists(Path.Combine(install, "c.dll")), "a file the update added must be removed again");
        Assert.Empty(Leftovers(install));
        Assert.False(Directory.Exists(UpdateApplier.StagingDirFor(install)));
    }

    [Fact]
    public void Apply_InstallsAPendingFileUnderItsRealName()
    {
        string install = MakeInstall("pending", new() { ["pdm-native-host.exe"] = "OLD-HOST" });
        string zip = MakeZip("update.zip", new() { ["pdm-native-host.exe" + InstallSwap.PendingSuffix] = "NEW-HOST" });

        using (HoldLikeARunningImage(Path.Combine(install, "pdm-native-host.exe")))
        {
            UpdateApplier.Apply(zip, install);
        }

        Assert.Equal("NEW-HOST", Read(install, "pdm-native-host.exe"));
        Assert.False(File.Exists(Path.Combine(install, "pdm-native-host.exe" + InstallSwap.PendingSuffix)));
    }

    [Fact]
    public void Apply_RejectsZipSlip_AndLeavesTheInstallUntouched()
    {
        string install = MakeInstall("slip", new() { ["PDM.exe"] = "OLD" });
        string zip = MakeZip("evil.zip", new() { ["PDM.exe"] = "NEW", ["../../escape.txt"] = "pwned" });

        Assert.Throws<IOException>(() => UpdateApplier.Apply(zip, install));

        Assert.Equal("OLD", Read(install, "PDM.exe"));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
    }

    [Fact]
    public void Apply_RejectsAnEntryThatOnlySharesThePrefixOfTheInstallFolder()
    {
        // "<root>\install.staging-evil\x" starts with "<root>\install.staging" as a string but is outside it.
        string install = MakeInstall("prefix", new() { ["PDM.exe"] = "OLD" });
        string zip = MakeZip("prefix.zip", new() { ["../prefix.staging-evil/x.txt"] = "pwned" });

        Assert.Throws<IOException>(() => UpdateApplier.Apply(zip, install));
        Assert.Equal("OLD", Read(install, "PDM.exe"));
    }

    [Fact]
    public void Apply_ReplacesAStagingFolderLeftByAnInterruptedUpdate()
    {
        string install = MakeInstall("interrupted", new() { ["PDM.exe"] = "OLD" });
        string staging = UpdateApplier.StagingDirFor(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "stale.dll"), "STALE");
        string zip = MakeZip("update.zip", new() { ["PDM.exe"] = "NEW" });

        UpdateApplier.Apply(zip, install);

        Assert.Equal("NEW", Read(install, "PDM.exe"));
        Assert.False(File.Exists(Path.Combine(install, "stale.dll")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
