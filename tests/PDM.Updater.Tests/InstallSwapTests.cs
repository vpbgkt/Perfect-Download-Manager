using PDM.Updater;

namespace PDM.Updater.Tests;

/// <summary>
/// The app's half of an update: finishing files the package shipped as <c>*.pdm-new</c> (the native
/// host, which an older launcher cannot replace while the browser runs it), cleaning up, and reading
/// the launcher's report.
/// </summary>
public sealed class InstallSwapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pdm-swap", Guid.NewGuid().ToString("N"));

    public InstallSwapTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string content)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void PromotePending_SwapsInTheNewHost_WhileTheOldOneIsRunning()
    {
        // A real running executable: Windows lets it be renamed but not overwritten or deleted, which
        // is how the browser holds pdm-native-host.exe. (ping.exe just stays running for a while.)
        string host = Path.Combine(_root, "pdm-native-host.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), host);
        Write("pdm-native-host.exe" + InstallSwap.PendingSuffix, "NEW");
        var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(host, "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            IReadOnlyList<string> promoted = InstallSwap.PromotePending(_root);

            Assert.Equal(new[] { host }, promoted);
            Assert.Equal("NEW", File.ReadAllText(host));
            Assert.False(File.Exists(host + InstallSwap.PendingSuffix));
            Assert.Equal(0, InstallSwap.CleanupAsides(_root)); // the running one cannot go yet
        }
        finally
        {
            try { running.Kill(); running.WaitForExit(5000); } catch (InvalidOperationException) { }
            running.Dispose();
        }

        Assert.Equal(1, InstallSwap.CleanupAsides(_root));
        Assert.Equal(new[] { host }, Directory.GetFiles(_root));
    }

    [Fact]
    public void PromotePending_LeavesAFileItCannotSwap_ForTheNextStart()
    {
        string host = Write("pdm-native-host.exe", "OLD");
        string pending = Write("pdm-native-host.exe" + InstallSwap.PendingSuffix, "NEW");
        var errors = new List<string>();

        using (new FileStream(host, FileMode.Open, FileAccess.Read, FileShare.Read)) // not even renamable
        {
            IReadOnlyList<string> promoted = InstallSwap.PromotePending(_root, (path, _) => errors.Add(path));
            Assert.Empty(promoted);
        }

        Assert.Equal(new[] { host }, errors);
        Assert.Equal("OLD", File.ReadAllText(host));
        Assert.True(File.Exists(pending), "kept so the next start retries");

        Assert.Single(InstallSwap.PromotePending(_root));
        Assert.Equal("NEW", File.ReadAllText(host));
    }

    [Fact]
    public void PromotePending_InstallsANewFileThatHadNoPredecessor()
    {
        Write("extra.dll" + InstallSwap.PendingSuffix, "NEW");

        InstallSwap.PromotePending(_root);

        Assert.Equal("NEW", File.ReadAllText(Path.Combine(_root, "extra.dll")));
    }

    [Fact]
    public void Outcome_RoundTrips_AndIsReportedOnlyOnce()
    {
        string path = Path.Combine(_root, "updates", "last-update.json");
        var written = new UpdateOutcome(false, "1.5.4", "A file PDM needed to replace is \"locked\".", DateTimeOffset.UtcNow);

        UpdateOutcomeFile.Write(path, written);
        UpdateOutcome? read = UpdateOutcomeFile.Take(path);

        Assert.NotNull(read);
        Assert.False(read!.Succeeded);
        Assert.Equal("1.5.4", read.Version);
        Assert.Equal(written.Error, read.Error);
        Assert.Equal(written.AtUtc, read.AtUtc);
        Assert.Null(UpdateOutcomeFile.Take(path));
    }

    [Fact]
    public void Outcome_Unreadable_IsIgnoredAndRemoved()
    {
        string path = Write("last-update.json", "{ not json");

        Assert.Null(UpdateOutcomeFile.Take(path));
        Assert.False(File.Exists(path));
    }
}
