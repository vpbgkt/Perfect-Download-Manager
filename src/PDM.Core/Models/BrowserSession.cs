using System.Text.Json.Serialization;

namespace PDM.Core.Models;

/// <summary>
/// One cookie copied from the user's browser by the extension (<c>chrome.cookies.getAll</c> for the
/// download's URL). The property names match what the extension sends, so the same type is used on
/// the wire and at rest.
/// </summary>
public sealed class BrowserCookie
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// The cookie's domain as the browser reports it: <c>.example.com</c> for a cookie that also applies
    /// to subdomains, <c>www.example.com</c> for a host-only cookie.
    /// </summary>
    [JsonPropertyName("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = "/";

    /// <summary>Only sent over HTTPS.</summary>
    [JsonPropertyName("secure")]
    public bool Secure { get; set; }

    [JsonPropertyName("httpOnly")]
    public bool HttpOnly { get; set; }

    /// <summary>Applies to exactly <see cref="Domain"/> and not its subdomains.</summary>
    [JsonPropertyName("hostOnly")]
    public bool HostOnly { get; set; }

    /// <summary>Expiry as Unix time in seconds (the browser's <c>expirationDate</c>); null for a session cookie.</summary>
    [JsonPropertyName("expires")]
    public double? Expires { get; set; }
}

/// <summary>
/// The browser's sign-in for one download: the cookies the browser holds for the download's URL, plus
/// the browser's User-Agent. This is what lets PDM fetch files that are only served to a signed-in user
/// (private Google Drive / OneDrive / Dropbox files, members areas, self-hosted file portals), the same
/// way IDM does: the browser integration hands the session over with the link.
///
/// <para>Sensitive. It is persisted only through an encrypted
/// <see cref="Abstractions.IBrowserSessionStore"/>, never in the plain-text sidecar state or the
/// catalog, it is never logged, and it is deleted once the download completes or is removed.</para>
/// </summary>
public sealed class BrowserSession
{
    /// <summary>Upper bound on cookies accepted from one capture, so a hostile payload cannot bloat state.</summary>
    public const int MaxCookies = 300;

    /// <summary>Upper bound on the User-Agent length accepted from a capture.</summary>
    public const int MaxUserAgentLength = 512;

    /// <summary>
    /// The captured cookies. Replaced wholesale (never mutated in place) when the server refreshes
    /// cookies during a transfer, so a reader always sees a consistent list.
    /// </summary>
    [JsonPropertyName("cookies")]
    public List<BrowserCookie> Cookies { get; set; } = new();

    /// <summary>The browser's User-Agent at capture time.</summary>
    [JsonPropertyName("userAgent")]
    public string? UserAgent { get; set; }

    /// <summary>
    /// True once a probe showed the site only accepts these cookies together with the browser's
    /// User-Agent (sessions some sites tie to the User-Agent). By default PDM keeps its own User-Agent
    /// (see <c>HttpClientProvider</c> for why), so this is only set when it was actually needed.
    /// </summary>
    [JsonPropertyName("sendUserAgent")]
    public bool SendUserAgent { get; set; }

    /// <summary>When the browser handed this session over.</summary>
    [JsonPropertyName("capturedUtc")]
    public DateTimeOffset CapturedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>True when there is at least one cookie to send.</summary>
    [JsonIgnore]
    public bool HasCookies => Cookies is { Count: > 0 };

    /// <summary>
    /// Builds a session from what the browser extension sent, dropping malformed entries and capping
    /// the size. Returns null when there is nothing usable (no cookies), which is the normal case for
    /// public files or when the user has not allowed the extension to read cookies.
    /// </summary>
    public static BrowserSession? FromCapture(IEnumerable<BrowserCookie>? cookies, string? userAgent)
    {
        if (cookies is null)
        {
            return null;
        }

        var kept = new List<BrowserCookie>();
        foreach (BrowserCookie? cookie in cookies)
        {
            if (cookie is null ||
                string.IsNullOrWhiteSpace(cookie.Name) ||
                string.IsNullOrWhiteSpace(cookie.Domain) ||
                HasControlCharacters(cookie.Name) ||
                HasControlCharacters(cookie.Value ?? string.Empty) ||
                HasControlCharacters(cookie.Domain) ||
                HasControlCharacters(cookie.Path ?? string.Empty))
            {
                continue;
            }

            kept.Add(cookie);
            if (kept.Count == MaxCookies)
            {
                break;
            }
        }

        if (kept.Count == 0)
        {
            return null;
        }

        string? ua = string.IsNullOrWhiteSpace(userAgent) ||
                     userAgent.Length > MaxUserAgentLength ||
                     HasControlCharacters(userAgent)
            ? null
            : userAgent.Trim();

        return new BrowserSession { Cookies = kept, UserAgent = ua, CapturedUtc = DateTimeOffset.UtcNow };
    }

    // CR/LF and other control characters would let a value break out of its HTTP header.
    private static bool HasControlCharacters(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>How a probe reached the file, when a <see cref="BrowserSession"/> was offered.</summary>
public enum BrowserSessionUse
{
    /// <summary>The file was fetched without the browser's session (public, or no session offered).</summary>
    None,

    /// <summary>The browser's cookies were needed; PDM's own User-Agent was accepted.</summary>
    Cookies,

    /// <summary>The browser's cookies were needed together with the browser's User-Agent.</summary>
    CookiesAndUserAgent
}
