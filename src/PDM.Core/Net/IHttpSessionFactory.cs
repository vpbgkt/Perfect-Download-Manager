using System.Net;

namespace PDM.Core.Net;

/// <summary>
/// Creates an <see cref="HttpClient"/> for one download that carries the browser's sign-in. The client
/// sends cookies from, and stores cookies the server sets into, the given container, re-scoping them to
/// each host on every redirect. Configured like the shared client in every other respect (TLS stack,
/// proxy, timeouts, default headers). The caller owns and disposes the returned client.
/// </summary>
public interface IHttpSessionFactory
{
    /// <param name="cookies">The download's cookie jar.</param>
    /// <param name="userAgent">
    /// User-Agent to send instead of PDM's own, or null to keep PDM's. Only passed when a site needs
    /// the browser's User-Agent together with its cookies.
    /// </param>
    HttpClient CreateClient(CookieContainer cookies, string? userAgent);
}
