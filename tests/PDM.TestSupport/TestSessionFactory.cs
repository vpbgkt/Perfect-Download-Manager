using System.Net;
using PDM.Core.Net;

namespace PDM.TestSupport;

/// <summary>
/// An <see cref="IHttpSessionFactory"/> for in-process tests. Each client applies its cookie jar the way
/// the real WinHTTP handler does (cookies matching the request URI go out; <c>Set-Cookie</c> comes back
/// into the jar) in front of a shared <see cref="HttpMessageHandler"/> such as
/// <see cref="InMemoryHttpHandler"/>, which disposing the client leaves alone.
/// </summary>
public sealed class TestSessionFactory : IHttpSessionFactory
{
    /// <summary>User-Agent sent when the caller does not ask for the browser's.</summary>
    public const string DefaultUserAgent = "PerfectDownloadManager/test";

    private readonly HttpMessageHandler _inner;
    private int _clientsCreated;

    public TestSessionFactory(HttpMessageHandler inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>How many session clients were created.</summary>
    public int ClientsCreated => _clientsCreated;

    public HttpClient CreateClient(CookieContainer cookies, string? userAgent)
    {
        Interlocked.Increment(ref _clientsCreated);
        var client = new HttpClient(new CookieJarHandler(cookies, _inner), disposeHandler: true);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent ?? DefaultUserAgent);
        return client;
    }

    private sealed class CookieJarHandler : HttpMessageHandler
    {
        private readonly CookieContainer _jar;
        private readonly HttpMessageInvoker _inner;

        public CookieJarHandler(CookieContainer jar, HttpMessageHandler inner)
        {
            _jar = jar;
            _inner = new HttpMessageInvoker(inner, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            string header = _jar.GetCookieHeader(uri);
            if (header.Length > 0)
            {
                request.Headers.TryAddWithoutValidation("Cookie", header);
            }

            HttpResponseMessage response = await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
            {
                foreach (string value in setCookies)
                {
                    _jar.SetCookies(uri, value);
                }
            }

            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose(); // does not dispose the shared inner handler
            }

            base.Dispose(disposing);
        }
    }
}
