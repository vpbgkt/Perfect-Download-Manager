using System.Text.Json.Serialization;

namespace PDM.Core.Models;

/// <summary>
/// A download capture request handed to PDM by the browser integration (via the native
/// messaging host and local IPC). Kept small and transport-agnostic.
///
/// <para><b>Browser session.</b> When the user has allowed the extension to read cookies, a capture
/// also carries the cookies the browser holds for the download's URL (and the redirect's original
/// URL) plus the browser's User-Agent, exactly what IDM's integration hands over. That is what lets
/// PDM download files that are only served to a signed-in user. Both fields are optional so an older
/// extension (or one without the permission) keeps working unchanged. See <see cref="BrowserSession"/>
/// for how the session is used, stored and discarded.</para>
/// </summary>
public sealed class DownloadRequest
{
    /// <summary>The absolute URL to download.</summary>
    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    /// <summary>Optional referrer page, for servers that require it.</summary>
    [JsonPropertyName("referrer")]
    public string? Referrer { get; init; }

    /// <summary>Optional suggested file name from the browser.</summary>
    [JsonPropertyName("filename")]
    public string? FileName { get; init; }

    /// <summary>Optional destination directory override.</summary>
    [JsonPropertyName("directory")]
    public string? Directory { get; init; }

    /// <summary>
    /// Optional cookies the browser holds for this download's URL. Null or empty when the extension
    /// could not (or was not allowed to) read them.
    /// </summary>
    [JsonPropertyName("cookies")]
    public List<BrowserCookie>? Cookies { get; init; }

    /// <summary>Optional browser User-Agent, sent alongside <see cref="Cookies"/>.</summary>
    [JsonPropertyName("userAgent")]
    public string? UserAgent { get; init; }

    /// <summary>The browser session this request carries, or null when it carries none.</summary>
    public BrowserSession? ToBrowserSession() => BrowserSession.FromCapture(Cookies, UserAgent);
}
