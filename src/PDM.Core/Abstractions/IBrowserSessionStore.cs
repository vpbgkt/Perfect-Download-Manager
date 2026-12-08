using PDM.Core.Models;

namespace PDM.Core.Abstractions;

/// <summary>
/// Keeps the browser sign-in (<see cref="BrowserSession"/>) of each download that needs one, keyed by
/// the download's id, so a paused or interrupted download can resume after PDM restarts.
///
/// <para>Implementations must protect the data at rest (the desktop app uses DPAPI through
/// <c>ISecretStore</c>) and must treat an unreadable entry as absent rather than throwing.</para>
/// </summary>
public interface IBrowserSessionStore
{
    /// <summary>Returns the session stored for <paramref name="downloadId"/>, or null when there is none.</summary>
    Task<BrowserSession?> LoadAsync(Guid downloadId, CancellationToken cancellationToken = default);

    /// <summary>Stores (or replaces) the session for <paramref name="downloadId"/>.</summary>
    Task SaveAsync(Guid downloadId, BrowserSession session, CancellationToken cancellationToken = default);

    /// <summary>Removes the session for <paramref name="downloadId"/>; a no-op when there is none.</summary>
    Task DeleteAsync(Guid downloadId, CancellationToken cancellationToken = default);
}
