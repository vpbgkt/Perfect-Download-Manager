namespace PDM.Core.Models;

/// <summary>
/// Metadata about a remote resource discovered during probing. Used to plan the
/// download strategy (segmented vs. single-stream) and to validate resume safety.
/// </summary>
public sealed class RemoteFileInfo
{
    /// <summary>The final URL after following redirects.</summary>
    public required Uri EffectiveUrl { get; init; }

    /// <summary>Total content length in bytes, or <c>null</c> if the server did not report it.</summary>
    public long? TotalBytes { get; init; }

    /// <summary>True when the server advertises support for HTTP range requests.</summary>
    public bool SupportsRanges { get; init; }

    /// <summary>Suggested file name derived from Content-Disposition or the URL path.</summary>
    public required string SuggestedFileName { get; init; }

    /// <summary>MIME type reported by the server, if any.</summary>
    public string? ContentType { get; init; }

    /// <summary>Entity tag used to detect server-side changes between sessions.</summary>
    public string? ETag { get; init; }

    /// <summary>Last-Modified header used as a weak validator for resume safety.</summary>
    public DateTimeOffset? LastModified { get; init; }

    /// <summary>
    /// Canonical name of the digest algorithm the server advertised (e.g. <c>SHA-256</c>), or null when
    /// it advertised none. Most servers do not, which is expected and never blocks a download.
    /// </summary>
    public string? DigestAlgorithm { get; init; }

    /// <summary>
    /// The expected content digest as base64, paired with <see cref="DigestAlgorithm"/>. When present,
    /// the completed file is hashed and compared against it before being delivered.
    /// </summary>
    public string? DigestValue { get; init; }

    /// <summary>
    /// Whether the probe needed the browser's session (cookies, and possibly its User-Agent) to reach
    /// the file. <see cref="BrowserSessionUse.None"/> when no session was offered or none was needed.
    /// </summary>
    public BrowserSessionUse SessionUse { get; init; }

    /// <summary>Returns a copy of this info with <see cref="SessionUse"/> set.</summary>
    public RemoteFileInfo WithSessionUse(BrowserSessionUse use) => new()
    {
        EffectiveUrl = EffectiveUrl,
        TotalBytes = TotalBytes,
        SupportsRanges = SupportsRanges,
        SuggestedFileName = SuggestedFileName,
        ContentType = ContentType,
        ETag = ETag,
        LastModified = LastModified,
        DigestAlgorithm = DigestAlgorithm,
        DigestValue = DigestValue,
        SessionUse = use
    };

    /// <summary>
    /// True when we know the total size and the server supports ranges, meaning a
    /// multi-connection segmented download is possible.
    /// </summary>
    public bool CanSegment => SupportsRanges && TotalBytes is > 0;

    /// <summary>
    /// True when the URL points at an HTML web page rather than a downloadable file:
    /// the server returned <c>text/html</c> or <c>application/xhtml+xml</c>. This lets the
    /// UI warn the user that we'd be downloading a page's HTML source, not the file they
    /// probably wanted, and suggest the browser extension for capturing real download URLs.
    /// </summary>
    public bool IsLikelyWebPage =>
        !string.IsNullOrEmpty(ContentType) &&
        (ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
         ContentType.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));
}
