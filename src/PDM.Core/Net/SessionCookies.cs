using System.Net;
using PDM.Core.Models;

namespace PDM.Core.Net;

/// <summary>
/// Converts a browser's cookies to a <see cref="CookieContainer"/> and back.
///
/// <para><b>Why a container and not a raw <c>Cookie</c> header.</b> A container sends each cookie only
/// to the hosts and paths it belongs to, re-evaluated on every redirect hop. A raw header set once on
/// the request would travel with the request through redirects, for example from a site's own download
/// endpoint to an S3 or CDN host, and hand that site's sign-in to a third party. The container also
/// picks up cookies the server sets along the way (Google Drive sets one on its virus-scan redirect),
/// which a raw header would drop.</para>
/// </summary>
public static class SessionCookies
{
    // CookieContainer's defaults (20 cookies per domain, 4 KB per cookie) are far below what a signed-in
    // browser holds for big sites: Google alone keeps 30+ cookies on .google.com. Truncating silently
    // would drop exactly the sign-in cookies we need.
    private const int Capacity = 4096;
    private const int PerDomainCapacity = 512;
    private const int MaxCookieSize = 16 * 1024;

    /// <summary>
    /// Builds a container holding <paramref name="cookies"/>. Cookies that are already expired, or that
    /// <see cref="CookieContainer"/> cannot represent (for example a value containing a comma or
    /// semicolon), are skipped; <paramref name="skipped"/> reports how many.
    /// </summary>
    public static CookieContainer CreateContainer(IEnumerable<BrowserCookie> cookies, out int skipped)
    {
        ArgumentNullException.ThrowIfNull(cookies);

        var container = new CookieContainer(Capacity, PerDomainCapacity, MaxCookieSize);
        skipped = 0;
        DateTime now = DateTime.UtcNow;

        foreach (BrowserCookie c in cookies)
        {
            if (!TryAdd(container, c, now))
            {
                skipped++;
            }
        }

        return container;
    }

    /// <inheritdoc cref="CreateContainer(IEnumerable{BrowserCookie}, out int)"/>
    public static CookieContainer CreateContainer(IEnumerable<BrowserCookie> cookies) =>
        CreateContainer(cookies, out _);

    /// <summary>
    /// Reads the container's current cookies back into browser form, so cookies the server refreshed
    /// during a transfer are kept for the next resume. Expired cookies are dropped.
    /// </summary>
    public static List<BrowserCookie> Snapshot(CookieContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        var result = new List<BrowserCookie>();
        foreach (Cookie c in container.GetAllCookies())
        {
            if (c.Expired)
            {
                continue;
            }

            // A domain cookie keeps its leading dot in the container; a host-only one (added from a URI,
            // or set by a server without a Domain attribute) has the bare host name.
            bool hostOnly = !c.Domain.StartsWith('.');
            result.Add(new BrowserCookie
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
                HostOnly = hostOnly,
                Expires = c.Expires == DateTime.MinValue
                    ? null
                    : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeMilliseconds() / 1000.0
            });
        }

        return result;
    }

    private static bool TryAdd(CookieContainer container, BrowserCookie c, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Domain))
        {
            return false;
        }

        DateTime? expires = null;
        if (c.Expires is double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return false;
            }

            // The browser reports far-future expiries (year 10000+) for "never"; clamp to what DateTime holds.
            double clamped = Math.Clamp(seconds, 0, 253_402_300_799); // 9999-12-31T23:59:59Z
            expires = DateTimeOffset.FromUnixTimeMilliseconds((long)(clamped * 1000)).UtcDateTime;
            if (expires <= nowUtc)
            {
                return false;
            }
        }

        string host = c.Domain.Trim().TrimStart('.').ToLowerInvariant();
        if (host.Length == 0 || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            return false;
        }

        string path = string.IsNullOrEmpty(c.Path) || c.Path[0] != '/' ? "/" : c.Path;

        try
        {
            var cookie = new Cookie(c.Name, c.Value ?? string.Empty, path)
            {
                Secure = c.Secure,
                HttpOnly = c.HttpOnly
            };

            if (expires is { } exp)
            {
                cookie.Expires = exp;
            }

            if (c.HostOnly)
            {
                // No Domain attribute: the container scopes the cookie to exactly this host, as the
                // browser does for a cookie that was set without one.
                container.Add(new Uri($"https://{host}{path}"), cookie);
            }
            else
            {
                // A leading dot makes it a domain cookie that also applies to subdomains.
                cookie.Domain = "." + host;
                container.Add(cookie);
            }

            return true;
        }
        catch (Exception ex) when (ex is CookieException or UriFormatException or ArgumentException)
        {
            return false;
        }
    }
}
