using System.Net;
using System.Net.Sockets;
using PDM.Core.Downloading;

namespace PDM.Core.Net;

/// <summary>A link that leads to this PC or the network it is on, where that is not allowed.</summary>
public sealed class LinkNotAllowedException : DownloadException
{
    public LinkNotAllowedException()
        : base("The link leads to this PC or the home network, which AI apps may not use.")
    {
    }
}

/// <summary>
/// Reaches the public internet only. Follows redirects itself so that every address on the way is checked,
/// not just the first.
///
/// <para><b>Why two inner handlers.</b> A name can resolve to a public address when it is checked and to
/// 127.0.0.1 a moment later. Over https that gains an attacker nothing: a program on this PC cannot
/// present the certificate of the attacker's site. So https keeps WinHTTP, which CDNs accept (see
/// <see cref="HttpClientProvider"/>). Plain http has no such protection, so it uses a connection opened to
/// the very address that was checked; without TLS there is no fingerprint for a CDN to object to.</para>
/// </summary>
public sealed class PublicOnlyHandler : HttpMessageHandler
{
    private const int MaxRedirects = 10;
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpMessageInvoker _secure;
    private readonly HttpMessageInvoker _plain;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly bool _viaProxy;

    /// <param name="proxy">The proxy from PDM's settings, or null.</param>
    public PublicOnlyHandler(IWebProxy? proxy = null)
        : this(HttpClientProvider.CreateHandler(proxy, followRedirects: false), null, Dns.GetHostAddressesAsync,
            viaProxy: proxy is not null)
    {
    }

    /// <summary>For tests: supplies the inner handlers and the name lookup.</summary>
    internal PublicOnlyHandler(
        HttpMessageHandler secure, HttpMessageHandler? plain,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, bool viaProxy = false)
    {
        _resolve = resolve;
        _viaProxy = viaProxy;
        _secure = new HttpMessageInvoker(secure);

        // Through a proxy the connection goes to the proxy, so there is no checked address to connect to.
        _plain = plain is null && viaProxy ? _secure : new HttpMessageInvoker(plain ?? CreatePlainHandler());
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpRequestMessage current = request;
        for (int redirects = 0; ; redirects++)
        {
            Uri uri = current.RequestUri!;
            await CheckAsync(uri, cancellationToken).ConfigureAwait(false);

            HttpResponseMessage response = await SendOnceAsync(current, cancellationToken).ConfigureAwait(false);
            response.RequestMessage = current;
            if (NextHop(uri, response) is not { } next)
            {
                return response;
            }

            response.Dispose();
            if (redirects == MaxRedirects)
            {
                throw new HttpRequestException("The link redirects too many times.");
            }

            var following = new HttpRequestMessage(HttpMethod.Get, next)
            {
                Version = current.Version,
                VersionPolicy = current.VersionPolicy
            };
            foreach (KeyValuePair<string, IEnumerable<string>> header in current.Headers)
            {
                if (!string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
                {
                    following.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            current = following;
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpMessageInvoker inner = request.RequestUri!.Scheme == Uri.UriSchemeHttps ? _secure : _plain;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HeadersTimeout);
        try
        {
            return await inner.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The server took too long to answer.");
        }
    }

    /// <summary>Where a redirect leads, or null when <paramref name="response"/> is the answer itself.</summary>
    private static Uri? NextHop(Uri from, HttpResponseMessage response)
    {
        bool redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        if (!redirect || response.Headers.Location is not { } location)
        {
            return null;
        }

        var next = new Uri(from, location);

        // From https to http is not followed, as WinHTTP does for every other download.
        return next.Scheme == Uri.UriSchemeHttps ||
               (next.Scheme == Uri.UriSchemeHttp && from.Scheme == Uri.UriSchemeHttp)
            ? next
            : null;
    }

    private async Task CheckAsync(Uri uri, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(uri.IdnHost, out IPAddress? literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await _resolve(uri.IdnHost, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException) when (_viaProxy)
            {
                return; // only the proxy can look names up on this network
            }
            catch (SocketException ex)
            {
                throw new HttpRequestException("The site's address could not be found.", ex);
            }
        }

        if (!addresses.All(PublicAddress.IsPublic))
        {
            throw new LinkNotAllowedException();
        }
    }

    private SocketsHttpHandler CreatePlainHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = HttpClientProvider.MaxConnectionsPerServer,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, token) =>
        {
            string host = context.DnsEndPoint.Host;
            IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? literal)
                ? [literal]
                : await _resolve(host, token).ConfigureAwait(false);
            if (addresses.Length == 0 || !addresses.All(PublicAddress.IsPublic))
            {
                throw new LinkNotAllowedException();
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _secure.Dispose();
            _plain.Dispose();
        }

        base.Dispose(disposing);
    }
}
