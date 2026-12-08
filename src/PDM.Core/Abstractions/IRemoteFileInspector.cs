using PDM.Core.Models;

namespace PDM.Core.Abstractions;

/// <summary>
/// Probes a remote URL to discover the metadata needed to plan a download:
/// total size, range support, effective (post-redirect) URL, and a file name.
/// </summary>
public interface IRemoteFileInspector
{
    /// <summary>
    /// Inspects <paramref name="url"/> and returns discovered metadata.
    /// Implementations must follow redirects and should degrade gracefully when a
    /// server omits headers (e.g. reporting an unknown size rather than throwing).
    /// </summary>
    /// <param name="url">The resource to inspect.</param>
    /// <param name="referrer">
    /// Optional referrer sent as the <c>Referer</c> header on the probe. Many servers reject a
    /// bare request (HTTP 403) for hot-link-protected files unless it carries the originating
    /// page, so forwarding the browser-captured referrer lets the probe succeed as it did in the
    /// browser. Ignored when null, empty, or not an absolute URL.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel probing.</param>
    Task<RemoteFileInfo> InspectAsync(Uri url, string? referrer = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspects <paramref name="url"/>, using the browser's sign-in when the plain request is not
    /// served the file. The result's <see cref="RemoteFileInfo.SessionUse"/> says whether (and how)
    /// the session was needed. Implementations that cannot send cookies ignore the session.
    /// </summary>
    /// <param name="url">The resource to inspect.</param>
    /// <param name="referrer">Optional referrer, as for the overload without a session.</param>
    /// <param name="session">The browser's cookies for this download, or null.</param>
    /// <param name="cancellationToken">Token used to cancel probing.</param>
    Task<RemoteFileInfo> InspectAsync(
        Uri url, string? referrer, BrowserSession? session, CancellationToken cancellationToken = default) =>
        InspectAsync(url, referrer, cancellationToken);
}
