namespace PDM.Core.Models;

/// <summary>
/// Serializable state for a download, persisted to a sidecar file so transfers can
/// resume after a pause, application restart, or crash. Kept intentionally simple
/// and self-contained so it can be written atomically as JSON.
/// </summary>
public sealed class DownloadState
{
    /// <summary>Stable identifier for the download.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The originally requested URL.</summary>
    public string SourceUrl { get; set; } = string.Empty;

    /// <summary>The effective URL after redirects (used for resuming segments).</summary>
    public string EffectiveUrl { get; set; } = string.Empty;

    /// <summary>
    /// Optional referrer page the download was initiated from. Sent as the <c>Referer</c> header
    /// on both the inspection probe and every segment request so downloads that a server only
    /// serves when the request carries a referrer (a very common hot-link protection) succeed
    /// exactly as they did in the browser. Persisted so a resumed transfer keeps sending it.
    /// </summary>
    public string? Referrer { get; set; }

    /// <summary>
    /// True when this download is fetched with the browser's sign-in (a <see cref="BrowserSession"/>).
    /// Only a marker: the cookies themselves live in an encrypted
    /// <see cref="Abstractions.IBrowserSessionStore"/>, never in this plain-text state. The download
    /// manager re-derives it from that store when it loads a download, so it need not survive in the
    /// catalog. Used to explain failures ("your sign-in has expired") instead of a bare status code.
    /// </summary>
    public bool UsesBrowserSession { get; set; }

    /// <summary>Absolute path to the final output file.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Total size in bytes, or <c>null</c> when unknown.</summary>
    public long? TotalBytes { get; set; }

    /// <summary>Whether the server supported range requests when the plan was created.</summary>
    public bool SupportsRanges { get; set; }

    /// <summary>
    /// True when the user explicitly chose to download this URL even though it is a web page (HTML).
    /// Persisted so the transfer does not later reject an HTML response as an expired/interstitial
    /// link — that guard only applies to downloads that were expected to be real files.
    /// </summary>
    public bool AllowWebPage { get; set; }

    /// <summary>Server ETag captured at plan time; used to detect content changes.</summary>
    public string? ETag { get; set; }

    /// <summary>Server Last-Modified captured at plan time; a weak resume validator.</summary>
    public DateTimeOffset? LastModified { get; set; }

    /// <summary>
    /// Digest algorithm the server advertised for this content (e.g. <c>SHA-256</c>), or null when it
    /// advertised none. Persisted so verification still happens after a resume or app restart.
    /// </summary>
    public string? ExpectedDigestAlgorithm { get; set; }

    /// <summary>
    /// Expected content digest as base64, paired with <see cref="ExpectedDigestAlgorithm"/>. When both
    /// are set, the completed file is hashed and must match before it is delivered. When null (the
    /// common case, since most servers publish no digest) the download completes on byte accounting
    /// alone.
    /// </summary>
    public string? ExpectedDigestValue { get; set; }

    /// <summary>
    /// SHA-256 (lowercase hex) given by whoever asked for the download, or null. Unlike
    /// <see cref="ExpectedDigestValue"/>, which is whatever the server happens to publish, this is a
    /// condition: a file that does not match it is never delivered.
    /// </summary>
    public string? RequiredSha256 { get; set; }

    /// <summary>
    /// The connected AI app that asked for this download, or null when the user did. Such a download only
    /// reaches the public internet (see <see cref="Net.PublicOnlyHandler"/>), never uses the browser's
    /// sign-in unless the user refreshes its link from the browser, and does not run the user's
    /// after-download command.
    /// </summary>
    public string? RequestedByApp { get; set; }

    /// <summary>Current lifecycle status.</summary>
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    /// <summary>Category this download belongs to.</summary>
    public DownloadCategory Category { get; set; } = DownloadCategory.General;

    /// <summary>Optional user-defined category label when <see cref="Category"/> is Custom.</summary>
    public string? CustomCategory { get; set; }

    /// <summary>Human-readable error message if the download failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>UTC timestamp when the download reached a terminal state.</summary>
    public DateTimeOffset? CompletedUtc { get; set; }

    /// <summary>The segments that make up this download.</summary>
    public List<DownloadSegment> Segments { get; set; } = new();

    /// <summary>UTC timestamp when the download was created.</summary>
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// UTC timestamp of the most recent transfer attempt. Used to judge whether a stored download URL
    /// is likely stale: a download paused and resumed moments later almost certainly still has a valid
    /// link, whereas one left for hours may have an expired signed/CDN URL. This lets a resume skip an
    /// unnecessary re-probe (a network round trip, and one more request against hosts that rate-limit).
    /// </summary>
    public DateTimeOffset? LastAttemptUtc { get; set; }

    /// <summary>
    /// True when the most recent transfer attempt ended in failure. Kept separate from
    /// <see cref="ErrorMessage"/> because resuming clears the user-facing error text before the next
    /// attempt starts, yet the fact that the last try failed is exactly what tells the engine the stored
    /// URL is a prime suspect and should be re-probed. Cleared once an attempt completes successfully.
    /// </summary>
    public bool LastAttemptFailed { get; set; }

    /// <summary>Total bytes transferred across all segments.</summary>
    public long BytesDownloaded => Segments.Sum(s => s.BytesDownloaded);

    /// <summary>True when every segment has finished transferring.</summary>
    public bool AllSegmentsComplete => Segments.Count > 0 && Segments.All(s => s.IsComplete);
}
