using System.Net;
using System.Net.Http.Headers;
using PDM.Core.Abstractions;
using PDM.Core.Models;
using PDM.Core.Util;

namespace PDM.Core.Net;

/// <summary>
/// Probes a URL using a single-byte range request (<c>Range: bytes=0-0</c>). This is
/// more reliable than HEAD across real-world servers and tells us in one round trip
/// whether ranges are supported (HTTP 206 + Content-Range) and the total size.
/// The response body is never read; only headers are consumed.
///
/// <para><b>Browser sign-in.</b> When a capture carries the browser's cookies, the probe tries, in
/// order: the cookies with PDM's own User-Agent; the cookies with the browser's User-Agent (for sites
/// that tie a session to it); and finally no session at all, which is exactly the request PDM made
/// before sign-in forwarding existed. A way that is "rejected" (a sign-in page, 401, 403 or 404) moves
/// on to the next, so a file that downloaded without the session still downloads. The result records
/// which way worked in <see cref="RemoteFileInfo.SessionUse"/>.</para>
/// </summary>
public sealed class RemoteFileInspector : IRemoteFileInspector
{
    private readonly HttpClient _client;
    private readonly IHttpSessionFactory? _sessions;

    public RemoteFileInspector(HttpClientProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _client = provider.Client;
        _sessions = provider;
    }

    /// <summary>Creates an inspector over a preconfigured client (useful for testing/DI).</summary>
    /// <param name="client">The shared client for requests without a browser session.</param>
    /// <param name="sessions">
    /// Creates clients that carry a browser session. Null disables sign-in probing: sessions are ignored.
    /// </param>
    public RemoteFileInspector(HttpClient client, IHttpSessionFactory? sessions = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _sessions = sessions;
    }

    /// <inheritdoc />
    public Task<RemoteFileInfo> InspectAsync(Uri url, string? referrer = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return ProbeAsync(_client, url, referrer, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RemoteFileInfo> InspectAsync(
        Uri url, string? referrer, BrowserSession? session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);

        if (session is not { HasCookies: true } || _sessions is null)
        {
            return await ProbeAsync(_client, url, referrer, cancellationToken).ConfigureAwait(false);
        }

        // Which User-Agent to pair with the cookies, in order. PDM's own first (null), because a browser
        // User-Agent over PDM's TLS fingerprint is what CDNs flag as impersonation (see
        // HttpClientProvider); the browser's when the site turns out to need it. A session that needed
        // it before tries it first, so a resume does not pay for the known-bad probe again.
        bool hasUserAgent = !string.IsNullOrWhiteSpace(session.UserAgent);
        string?[] userAgents = session.SendUserAgent && hasUserAgent
            ? new[] { session.UserAgent, null }
            : hasUserAgent ? new[] { null, session.UserAgent } : new string?[] { null };

        foreach (string? userAgent in userAgents)
        {
            RemoteFileInfo? info = await TryWithSessionAsync(url, referrer, session, userAgent, cancellationToken)
                .ConfigureAwait(false);
            if (info is not null)
            {
                return info.WithSessionUse(userAgent is null
                    ? BrowserSessionUse.Cookies
                    : BrowserSessionUse.CookiesAndUserAgent);
            }
        }

        // The session did not get the file. Make the plain request PDM always made, so its outcome
        // (a file, a web page, or the server's error) is reported exactly as it was before.
        return await ProbeAsync(_client, url, referrer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Probes with the session's cookies. Returns the info when that reached the file, or null when the
    /// server rejected it (a web page, 401, 403 or 404) so the caller can try the next way. Any other
    /// failure (network error, server error, cancellation) propagates: another way would not fix it.
    /// On success the session takes on any cookies the server set along the way.
    /// </summary>
    private async Task<RemoteFileInfo?> TryWithSessionAsync(
        Uri url, string? referrer, BrowserSession session, string? userAgent, CancellationToken cancellationToken)
    {
        CookieContainer jar = SessionCookies.CreateContainer(session.Cookies);
        using HttpClient client = _sessions!.CreateClient(jar, userAgent);

        RemoteFileInfo info;
        try
        {
            info = await ProbeAsync(client, url, referrer, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (IsRejection(ex.StatusCode))
        {
            return null;
        }

        if (info.IsLikelyWebPage)
        {
            return null;
        }

        session.Cookies = SessionCookies.Snapshot(jar);
        return info;
    }

    private static bool IsRejection(HttpStatusCode? status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private static async Task<RemoteFileInfo> ProbeAsync(
        HttpClient client, Uri url, string? referrer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);

        // Forward the originating page as the Referer so hot-link-protected resources that the
        // browser could fetch (because it sent a referrer) are not rejected with a 403 here.
        if (!string.IsNullOrWhiteSpace(referrer) &&
            Uri.TryCreate(referrer, UriKind.Absolute, out Uri? referrerUri))
        {
            request.Headers.Referrer = referrerUri;
        }

        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        // Treat 2xx as success. A 416 (range not satisfiable) can happen for empty
        // files; fall back to treating the resource as zero-length without ranges.
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return BuildInfo(url, response, totalBytes: 0, supportsRanges: false);
        }

        response.EnsureSuccessStatusCode();

        bool supportsRanges = response.StatusCode == HttpStatusCode.PartialContent;
        long? total = ResolveTotalBytes(response, supportsRanges);

        // Some servers advertise Accept-Ranges: bytes on a 200 response even when they
        // did not honor our probe range. Trust an explicit 206 first, then the header.
        if (!supportsRanges && response.Headers.AcceptRanges.Contains("bytes") && total is > 0)
        {
            supportsRanges = true;
        }

        return BuildInfo(url, response, total, supportsRanges);
    }

    private static long? ResolveTotalBytes(HttpResponseMessage response, bool supportsRanges)
    {
        // For a 206 the authoritative total is the length component of Content-Range.
        if (supportsRanges && response.Content.Headers.ContentRange is { Length: { } length })
        {
            return length;
        }

        // For a 200 the server ignored our range, so Content-Length is the full size.
        if (!supportsRanges)
        {
            return response.Content.Headers.ContentLength;
        }

        return response.Content.Headers.ContentLength;
    }

    private static RemoteFileInfo BuildInfo(
        Uri requestedUrl, HttpResponseMessage response, long? totalBytes, bool supportsRanges)
    {
        Uri effective = response.RequestMessage?.RequestUri ?? requestedUrl;
        string? contentType = response.Content.Headers.ContentType?.ToString();
        string fileName = FileNameResolver.Resolve(
            effective, response.Content.Headers.ContentDisposition, contentType);

        // Opportunistically pick up a content digest (Repr-Digest / Digest / Content-MD5) so the
        // finished file can be verified byte-for-byte. Servers rarely advertise one; when absent this
        // is simply null and the download proceeds and completes as usual.
        (string Algorithm, string Value)? digest = ContentDigest.TryExtract(response);

        return new RemoteFileInfo
        {
            EffectiveUrl = effective,
            TotalBytes = totalBytes,
            SupportsRanges = supportsRanges,
            SuggestedFileName = fileName,
            ContentType = contentType,
            ETag = response.Headers.ETag?.ToString(),
            LastModified = response.Content.Headers.LastModified,
            DigestAlgorithm = digest?.Algorithm,
            DigestValue = digest?.Value
        };
    }
}
