using PDM.Core.Abstractions;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.TestSupport;

namespace PDM.Infrastructure.Tests;

/// <summary>
/// The life of a download's browser sign-in in the manager: kept only while the download needs it,
/// survives a restart through the session store, and is deleted once the download is done with it.
/// </summary>
public sealed class BrowserSessionManagerTests : IAsyncLifetime, IDisposable
{
    private static readonly Uri Url = new("https://files.test/private.bin");

    private readonly string _root;
    private readonly string _downloadDir;
    private readonly string _stateDir;
    private readonly string _dbPath;
    private readonly List<DownloadManager> _managers = new();

    public BrowserSessionManagerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdm-session", Guid.NewGuid().ToString("N"));
        _downloadDir = Path.Combine(_root, "downloads");
        _stateDir = Path.Combine(_root, "state");
        _dbPath = Path.Combine(_root, "pdm.db");
        Directory.CreateDirectory(_downloadDir);
        Directory.CreateDirectory(_stateDir);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (DownloadManager manager in _managers)
        {
            await manager.DisposeAsync();
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static byte[] MakeContent(int size)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = (byte)((i * 7 + 1) & 0xFF);
        }

        return data;
    }

    private static BrowserSession Session() => new()
    {
        Cookies = { new BrowserCookie { Name = "SID", Value = "good", Domain = ".files.test", Path = "/" } },
        UserAgent = "Mozilla/5.0 TestBrowser"
    };

    private async Task<DownloadManager> BuildManagerAsync(InMemoryHttpHandler handler, IBrowserSessionStore store)
    {
        var settings = new AppSettings
        {
            DefaultDownloadDirectory = _downloadDir,
            MaxSimultaneousDownloads = 2,
            MaxConnectionsPerDownload = 4,
            AutoStartAddedDownloads = true
        };

        var client = new HttpClient(handler);
        var factory = new TestSessionFactory(handler);
        var engine = new DownloadEngine(new RemoteFileInspector(client, factory), new JsonSidecarStateStore(_stateDir),
            client, sessions: factory);
        var repo = new SqliteDownloadRepository(_dbPath);
        await repo.InitializeAsync();

        var manager = new DownloadManager(engine, repo, settings, sessionStore: store);
        await manager.InitializeAsync();
        _managers.Add(manager);
        return manager;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), $"Timed out waiting for: {what}");
    }

    [Fact]
    public async Task SignInDownload_Completes_ThenItsSessionIsDeleted()
    {
        byte[] content = MakeContent(192 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var store = new InMemoryBrowserSessionStore();
        DownloadManager manager = await BuildManagerAsync(handler, store);

        ManagedDownload download = await manager.AddAsync(Url, _downloadDir, session: Session());
        Assert.True(download.State.UsesBrowserSession);

        await WaitUntilAsync(() => download.State.Status == DownloadStatus.Completed, "download completes");
        Assert.Equal(content, await File.ReadAllBytesAsync(download.State.DestinationPath));
        Assert.All(handler.CookieHeaders, h => Assert.Contains("SID=good", h));

        await WaitUntilAsync(() => store.Count == 0, "session deleted after completion");
    }

    [Fact]
    public async Task SignInDownload_ResumesAfterARestart_WithTheStoredSession()
    {
        byte[] content = MakeContent(192 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var store = new InMemoryBrowserSessionStore(); // stands in for the encrypted on-disk store

        DownloadManager first = await BuildManagerAsync(handler, store);
        ManagedDownload added = await first.AddAsync(Url, _downloadDir, saveForLater: true, session: Session());
        Guid id = added.Id;
        Assert.NotNull(await store.LoadAsync(id));
        await first.DisposeAsync();
        _managers.Remove(first);

        // A new manager over the same catalog knows nothing about the session until it loads it.
        DownloadManager second = await BuildManagerAsync(handler, store);
        ManagedDownload reloaded = second.Downloads.Single(d => d.Id == id);
        await second.ResumeAsync(id);

        await WaitUntilAsync(() => reloaded.State.Status is DownloadStatus.Completed or DownloadStatus.Failed,
            "resumed download finishes");
        Assert.Equal(DownloadStatus.Completed, reloaded.State.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(reloaded.State.DestinationPath));
    }

    [Fact]
    public async Task RemovingADownload_DeletesItsSession()
    {
        var handler = new InMemoryHttpHandler(MakeContent(64 * 1024)) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var store = new InMemoryBrowserSessionStore();
        DownloadManager manager = await BuildManagerAsync(handler, store);

        ManagedDownload download = await manager.AddAsync(Url, _downloadDir, saveForLater: true, session: Session());
        Assert.Equal(1, store.Count);

        await manager.RemoveAsync(download.Id, deleteFiles: true);

        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task PublicDownload_KeepsNoSession()
    {
        var handler = new InMemoryHttpHandler(MakeContent(64 * 1024)) { FileName = "public.bin" };
        var store = new InMemoryBrowserSessionStore();
        DownloadManager manager = await BuildManagerAsync(handler, store);

        ManagedDownload download = await manager.AddAsync(Url, _downloadDir, saveForLater: true);

        Assert.False(download.State.UsesBrowserSession);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task RefreshFromBrowser_ReplacesAnExpiredSessionWithTheFreshOne()
    {
        byte[] content = MakeContent(64 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var store = new InMemoryBrowserSessionStore();
        DownloadManager manager = await BuildManagerAsync(handler, store);

        ManagedDownload download = await manager.AddAsync(Url, _downloadDir, saveForLater: true, session: Session());

        // The site rotates the sign-in: the stored cookie no longer works, the browser has a new one.
        handler.RequiredCookie = "SID=fresh";
        var fresh = new BrowserSession
        {
            Cookies = { new BrowserCookie { Name = "SID", Value = "fresh", Domain = ".files.test", Path = "/" } }
        };

        RefreshCaptureResult result = await manager.TryRefreshFromCaptureAsync(download.Id, Url, null, fresh);

        Assert.Equal(RefreshMatch.Applied, result.Match);
        BrowserSession? stored = await store.LoadAsync(download.Id);
        Assert.Equal("fresh", Assert.Single(stored!.Cookies, c => c.Name == "SID").Value);

        await WaitUntilAsync(() => download.State.Status == DownloadStatus.Completed, "refreshed download completes");
        Assert.Equal(content, await File.ReadAllBytesAsync(download.State.DestinationPath));
    }
}
