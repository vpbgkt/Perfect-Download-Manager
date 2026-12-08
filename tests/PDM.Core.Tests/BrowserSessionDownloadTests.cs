using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.TestSupport;

namespace PDM.Core.Tests;

/// <summary>
/// Downloads behind a sign-in: the probe's order of attempts (cookies, cookies + browser User-Agent,
/// then the plain request), and transfers that carry the session on every segment.
/// </summary>
public sealed class BrowserSessionDownloadTests : IDisposable
{
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0) TestBrowser/1.0";
    private static readonly Uri Url = new("https://files.test/private.bin");

    private readonly string _root;
    private readonly string _downloadDir;
    private readonly string _stateDir;

    public BrowserSessionDownloadTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdm-tests", Guid.NewGuid().ToString("N"));
        _downloadDir = Path.Combine(_root, "downloads");
        _stateDir = Path.Combine(_root, "state");
        Directory.CreateDirectory(_downloadDir);
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static byte[] MakeContent(int size)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = (byte)((i * 13 + 5) & 0xFF);
        }

        return data;
    }

    private static BrowserSession Session(string sid = "good", string? userAgent = BrowserUserAgent) => new()
    {
        Cookies = { new BrowserCookie { Name = "SID", Value = sid, Domain = ".files.test", Path = "/" } },
        UserAgent = userAgent
    };

    private static (RemoteFileInspector Inspector, InMemoryHttpHandler Handler, TestSessionFactory Factory)
        Inspector(byte[] content, Action<InMemoryHttpHandler> configure)
    {
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin" };
        configure(handler);
        var factory = new TestSessionFactory(handler);
        return (new RemoteFileInspector(new HttpClient(handler), factory), handler, factory);
    }

    [Fact]
    public async Task Probe_WithoutSession_GetsTheSignInPage()
    {
        var (inspector, _, factory) = Inspector(MakeContent(1024), h => h.RequiredCookie = "SID=good");

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, session: null);

        Assert.True(info.IsLikelyWebPage);
        Assert.Equal(BrowserSessionUse.None, info.SessionUse);
        Assert.Equal(0, factory.ClientsCreated);
    }

    [Fact]
    public async Task Probe_WithSession_ReachesTheFile_WithPdmsOwnUserAgent()
    {
        var (inspector, handler, _) = Inspector(MakeContent(4096), h => h.RequiredCookie = "SID=good");

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, Session());

        Assert.False(info.IsLikelyWebPage);
        Assert.Equal(4096, info.TotalBytes);
        Assert.Equal(BrowserSessionUse.Cookies, info.SessionUse);
        Assert.Contains("SID=good", handler.CookieHeaders.Single());
        Assert.Equal(TestSessionFactory.DefaultUserAgent, handler.UserAgents.Single());
    }

    [Fact]
    public async Task Probe_SiteThatTiesTheSessionToTheUserAgent_RetriesWithTheBrowsers()
    {
        var (inspector, handler, _) = Inspector(MakeContent(4096), h =>
        {
            h.RequiredCookie = "SID=good";
            h.RequiredUserAgent = "TestBrowser";
        });

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, Session());

        Assert.Equal(BrowserSessionUse.CookiesAndUserAgent, info.SessionUse);
        Assert.Equal(new[] { TestSessionFactory.DefaultUserAgent, BrowserUserAgent }, handler.UserAgents.ToArray());
    }

    [Fact]
    public async Task Probe_SessionKnownToNeedTheUserAgent_TriesItFirst()
    {
        var (inspector, handler, _) = Inspector(MakeContent(4096), h =>
        {
            h.RequiredCookie = "SID=good";
            h.RequiredUserAgent = "TestBrowser";
        });
        BrowserSession session = Session();
        session.SendUserAgent = true;

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, session);

        Assert.Equal(BrowserSessionUse.CookiesAndUserAgent, info.SessionUse);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Probe_RejectedSession_FallsBackToThePlainRequest()
    {
        // A stale sign-in the server refuses, on a file it serves to anyone: must still download, as it
        // did before sign-in forwarding existed.
        var (inspector, handler, _) = Inspector(MakeContent(4096), h => h.RejectedCookie = "SID=stale");

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, Session("stale"));

        Assert.False(info.IsLikelyWebPage);
        Assert.Equal(BrowserSessionUse.None, info.SessionUse);
        Assert.Equal(3, handler.RequestCount); // cookies, cookies + browser UA, plain
        Assert.Null(handler.CookieHeaders.Last());
    }

    [Fact]
    public async Task Probe_WithoutASessionFactory_IgnoresTheSession()
    {
        var handler = new InMemoryHttpHandler(MakeContent(1024)) { RequiredCookie = "SID=good" };
        var inspector = new RemoteFileInspector(new HttpClient(handler));

        RemoteFileInfo info = await inspector.InspectAsync(Url, null, Session());

        Assert.True(info.IsLikelyWebPage);
        Assert.Null(handler.CookieHeaders.Single());
    }

    [Fact]
    public async Task Probe_KeepsCookiesTheServerSets()
    {
        var (inspector, _, _) = Inspector(MakeContent(1024), h =>
        {
            h.RequiredCookie = "SID=good";
            h.SetCookie = "download_warning=ok; Path=/";
        });
        BrowserSession session = Session();

        await inspector.InspectAsync(Url, null, session);

        Assert.Contains(session.Cookies, c => c.Name == "download_warning" && c.Value == "ok");
    }

    private DownloadEngine Engine(InMemoryHttpHandler handler, TestSessionFactory factory, DownloadOptions options)
    {
        var client = new HttpClient(handler);
        return new DownloadEngine(new RemoteFileInspector(client, factory), new JsonSidecarStateStore(_stateDir),
            client, options, sessions: factory);
    }

    private static DownloadOptions FastOptions() => new()
    {
        MinSegmentSize = 32 * 1024,
        MaxConnections = 4,
        ReadBufferSize = 8192,
        MaxRetriesPerSegment = 1,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10)
    };

    [Fact]
    public async Task Download_WithSession_SendsItOnEverySegment_AndKeepsRefreshedCookies()
    {
        byte[] content = MakeContent(256 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var factory = new TestSessionFactory(handler);
        DownloadEngine engine = Engine(handler, factory, FastOptions());
        BrowserSession session = Session();

        DownloadState state = await engine.PrepareAsync(Url, _downloadDir, session: session);
        Assert.True(state.UsesBrowserSession);

        // The server rotates a cookie during the transfer.
        handler.SetCookie = "rotated=2; Path=/";
        await engine.RunAsync(state, session: session);

        Assert.Equal(DownloadStatus.Completed, state.Status);
        Assert.True(state.Segments.Count > 1, "expected a multi-connection download");
        Assert.Equal(content, await File.ReadAllBytesAsync(state.DestinationPath));
        Assert.All(handler.CookieHeaders, h => Assert.Contains("SID=good", h));
        Assert.Contains(session.Cookies, c => c.Name == "rotated" && c.Value == "2");
    }

    [Fact]
    public async Task Download_WithoutSession_UsesTheSharedClient()
    {
        byte[] content = MakeContent(64 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "public.bin" };
        var factory = new TestSessionFactory(handler);
        DownloadEngine engine = Engine(handler, factory, FastOptions());

        DownloadState state = await engine.PrepareAsync(Url, _downloadDir);
        await engine.RunAsync(state);

        Assert.False(state.UsesBrowserSession);
        Assert.Equal(DownloadStatus.Completed, state.Status);
        Assert.Equal(0, factory.ClientsCreated);
    }

    [Fact]
    public async Task Download_WhoseSessionIsGone_FailsSayingHowToRefreshTheSignIn()
    {
        byte[] content = MakeContent(64 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var factory = new TestSessionFactory(handler);
        DownloadEngine engine = Engine(handler, factory, FastOptions());

        DownloadState state = await engine.PrepareAsync(Url, _downloadDir, session: Session());

        // E.g. the encrypted store could not be read after a restart: the run goes out without cookies.
        DownloadException ex = await Assert.ThrowsAsync<DownloadException>(() => engine.RunAsync(state, session: null));
        Assert.Contains("sign-in", ex.Message);
        Assert.Contains("Refresh from browser", ex.Message);
    }

    [Fact]
    public async Task Download_WhoseSignInExpired_SaysSoOnA403()
    {
        byte[] content = MakeContent(64 * 1024);
        var handler = new InMemoryHttpHandler(content) { FileName = "private.bin", RequiredCookie = "SID=good" };
        var factory = new TestSessionFactory(handler);
        DownloadEngine engine = Engine(handler, factory, FastOptions());
        BrowserSession session = Session();

        DownloadState state = await engine.PrepareAsync(Url, _downloadDir, session: session);
        handler.RejectedCookie = "SID=good"; // the site has since revoked the session

        DownloadException ex = await Assert.ThrowsAsync<DownloadException>(() => engine.RunAsync(state, session: session));
        Assert.Contains("403", ex.Message);
        Assert.Contains("sign-in", ex.Message);
    }
}
