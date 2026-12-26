using System.Net;

namespace PDM.Core.Net;

/// <summary>
/// Builds and owns a single <see cref="HttpClient"/> configured for downloading:
/// redirect following, connection pooling suited to many parallel segments,
/// automatic decompression disabled (we want raw bytes and accurate sizes), and a
/// generous per-request timeout since large transfers are streamed manually.
///
/// <para>
/// <b>Why WinHTTP instead of the managed SocketsHttpHandler.</b>
/// Anti-bot layers such as Cloudflare do not just look at the User-Agent — they fingerprint the
/// TLS <c>ClientHello</c> (JA3/JA4: cipher order, extensions, supported groups, ALPN, etc.). .NET's
/// managed TLS stack (SslStream, used by SocketsHttpHandler) produces a distinctive fingerprint that
/// these services flag as "non-browser bot" and answer with <c>403 Forbidden</c> — for EVERY request,
/// regardless of the headers we send. This was reproduced against https://samfw.com: the managed
/// handler got 403 on both the file and the site root, on HTTP/1.1 and HTTP/2, on TLS 1.2 and 1.3,
/// even with a full set of browser headers, while the OS HTTP stack (winhttp.dll — the same family
/// curl.exe, WinINet, and download managers like IDM use) got a normal 206 Partial Content.
/// Routing through <see cref="WinHttpHandler"/> makes PDM present the operating system's TLS
/// fingerprint, which these CDNs accept.
/// </para>
///
/// <para>
/// <b>Why we keep an honest, non-browser User-Agent.</b>
/// Counter-intuitively, spoofing a Chrome User-Agent over the WinHTTP fingerprint made things WORSE:
/// Cloudflare treats "Chrome UA + non-Chrome TLS fingerprint" as an impersonation attempt and blocks
/// it (403), whereas an honest client UA ("PerfectDownloadManager/...") over the OS fingerprint is a
/// self-consistent, non-deceptive client and is allowed through. So we deliberately do NOT fake a
/// browser UA — a consistent identity beats a mismatched disguise.
/// </para>
///
/// <para>
/// On non-Windows platforms (developer machines, CI) we fall back to <see cref="SocketsHttpHandler"/>
/// so the library still builds and runs; the shipping product is Windows-only, where the WinHTTP
/// path is always taken.
/// </para>
/// </summary>
public sealed class HttpClientProvider : IHttpSessionFactory, IDisposable
{
    /// <summary>Default User-Agent used when the caller does not supply one.</summary>
    public const string DefaultUserAgent = "PerfectDownloadManager/1.0 (Windows)";

    /// <summary>Matches the previous SocketsHttpHandler.MaxConnectionsPerServer so many segments run in parallel.</summary>
    internal const int MaxConnectionsPerServer = 64;

    private readonly HttpMessageHandler _handler;
    private readonly HttpClient _client;
    private readonly IWebProxy? _proxy;
    private readonly string _userAgent;
    private readonly Lazy<HttpClient> _publicOnly;
    private bool _disposed;

    public HttpClientProvider(IWebProxy? proxy = null, string? userAgent = null)
    {
        _proxy = proxy;
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent;
        _handler = CreateHandler(proxy);

        _client = new HttpClient(_handler, disposeHandler: false)
        {
            // Per-request timeout is effectively unbounded; segment reads enforce their
            // own cancellation. Header/connect timeouts are handled by the handler.
            Timeout = Timeout.InfiniteTimeSpan
        };

        ApplyDefaultHeaders(_client, _userAgent);

        _publicOnly = new Lazy<HttpClient>(() =>
        {
            var client = new HttpClient(new PublicOnlyHandler(_proxy)) { Timeout = Timeout.InfiniteTimeSpan };
            ApplyDefaultHeaders(client, _userAgent);
            return client;
        });
    }

    /// <summary>
    /// Creates a client for one download that carries the browser's sign-in (see
    /// <see cref="IHttpSessionFactory"/>). It gets its own handler, because a cookie container belongs
    /// to a handler and each sign-in download needs its own jar; the shared client used by every other
    /// download is untouched. The caller disposes the returned client, which disposes its handler.
    /// </summary>
    public HttpClient CreateClient(CookieContainer cookies, string? userAgent)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var client = new HttpClient(CreateHandler(_proxy, cookies), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        if (string.IsNullOrWhiteSpace(userAgent) || !TryApplyDefaultHeaders(client, userAgent))
        {
            client.DefaultRequestHeaders.Clear();
            ApplyDefaultHeaders(client, _userAgent);
        }

        return client;
    }

    private static void ApplyDefaultHeaders(HttpClient client, string userAgent)
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        ApplyContentHeaders(client);
    }

    // A browser User-Agent is free text that may not parse as product tokens; accept it as-is, but
    // only when it is a valid header value.
    private static bool TryApplyDefaultHeaders(HttpClient client, string userAgent)
    {
        if (!client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent))
        {
            return false;
        }

        ApplyContentHeaders(client);
        return true;
    }

    private static void ApplyContentHeaders(HttpClient client)
    {
        // Ask for the bytes verbatim (no gzip/deflate/br). We stream to disk and rely on exact
        // Content-Length / Content-Range values for segmentation and resume, which transparent
        // decompression would invalidate. This mirrors what resumable download managers do.
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");

        // A generic Accept keeps us looking like a plain file client without pretending to be a
        // browser (see the class remarks on why we avoid a browser disguise).
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
    }

    /// <summary>
    /// Creates the platform-appropriate HTTP message handler. On Windows this is the WinHTTP-backed
    /// handler whose TLS fingerprint CDNs accept (see class remarks); elsewhere it is the managed
    /// SocketsHttpHandler so the library remains cross-platform for tests and development.
    ///
    /// <para>Exposed so the cross-platform <c>PDM.Platform.IHttpHandlerFactory</c> seam can delegate
    /// to this single source of truth instead of duplicating the handler configuration.</para>
    /// </summary>
    /// <param name="proxy">Explicit proxy, or null for a direct connection.</param>
    /// <param name="cookies">
    /// A download's cookie jar (the browser's sign-in), or null for the shared handler. With a jar the
    /// handler sends only the cookies that match each request's host and path, including on every
    /// redirect hop, and stores cookies the server sets.
    /// </param>
    /// <param name="followRedirects">False when the caller follows redirects itself.</param>
    public static HttpMessageHandler CreateHandler(
        IWebProxy? proxy = null, CookieContainer? cookies = null, bool followRedirects = true)
    {
        if (OperatingSystem.IsWindows())
        {
            // WinHTTP path — the fix for CDN TLS-fingerprint 403s (see class remarks).
            var winHttp = new WinHttpHandler
            {
                AutomaticRedirection = followRedirects,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = DecompressionMethods.None,
                MaxConnectionsPerServer = MaxConnectionsPerServer,

                // WHY THESE TIMEOUTS ARE GENEROUS (not the ~30s defaults):
                // During a fast multi-connection download the OS write cache fills within seconds; when
                // it does, WriteAsync blocks while a throughput-limited disk (typical on cloud VMs)
                // drains. While a connection is blocked on disk it stops draining its socket, so
                // WinHTTP's receive buffer fills, TCP flow control pauses the server, and WinHTTP sees
                // "no data received" — with the default 30s ReceiveDataTimeout it then aborts the
                // connection. With 16 connections that produced frequent mid-download drops and
                // eventually a failed segment, even though nothing was actually wrong: the pause was
                // just normal disk backpressure. A generous receive-data timeout lets a transfer ride
                // through those disk-bound pauses instead of being killed by them.
                //
                // Genuine dead connections are still caught quickly by the worker's own inactivity
                // watchdog (DownloadOptions.StallTimeout, armed only while we are actively reading), so
                // raising the WinHTTP receive timeout does not make real stalls linger.
                ReceiveDataTimeout = TimeSpan.FromMinutes(5),
                ReceiveHeadersTimeout = TimeSpan.FromSeconds(60),
                SendTimeout = TimeSpan.FromSeconds(60),

                // Preserve the previous behaviour: only use a proxy when one was explicitly
                // configured in settings. (WinHTTP could also inherit the WinINet/system proxy,
                // but we keep parity to avoid surprising users on unusual networks.)
                WindowsProxyUsePolicy = proxy is not null
                    ? WindowsProxyUsePolicy.UseCustomProxy
                    : WindowsProxyUsePolicy.DoNotUseProxy,
                Proxy = proxy
            };

            if (cookies is not null)
            {
                // WinHTTP's own cookie handling is turned off and the jar is applied per request and
                // per redirect hop (WinHttpHandler re-computes the Cookie header for each new URI).
                winHttp.CookieUsePolicy = CookieUsePolicy.UseSpecifiedCookieContainer;
                winHttp.CookieContainer = cookies;
            }

            return winHttp;
        }

        // Non-Windows fallback (dev/CI only). Not exercised by the shipping Windows product.
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = followRedirects,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = MaxConnectionsPerServer,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            UseProxy = proxy is not null,
            Proxy = proxy
        };

        if (cookies is not null)
        {
            sockets.UseCookies = true;
            sockets.CookieContainer = cookies;
        }

        return sockets;
    }

    /// <summary>The shared, configured client. Safe for concurrent use.</summary>
    public HttpClient Client
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _client;
        }
    }

    /// <summary>
    /// Like <see cref="Client"/>, but refuses links that lead to this PC or its network. For links that
    /// did not come from the user.
    /// </summary>
    public HttpClient PublicOnlyClient
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _publicOnly.Value;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client.Dispose();
        _handler.Dispose();
        if (_publicOnly.IsValueCreated)
        {
            _publicOnly.Value.Dispose();
        }
    }
}
