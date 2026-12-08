using System.Collections.Concurrent;
using PDM.Core.Abstractions;
using PDM.Core.Models;

namespace PDM.Core.Persistence;

/// <summary>
/// An <see cref="IBrowserSessionStore"/> that keeps sessions for the life of the process only. The
/// default when no encrypted store is supplied (tests, the CLI): sign-in downloads work, but a session
/// does not survive a restart, so such a download must be re-captured from the browser to resume.
/// </summary>
public sealed class InMemoryBrowserSessionStore : IBrowserSessionStore
{
    private readonly ConcurrentDictionary<Guid, BrowserSession> _sessions = new();

    /// <summary>Number of stored sessions (for tests).</summary>
    public int Count => _sessions.Count;

    public Task<BrowserSession?> LoadAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_sessions.TryGetValue(downloadId, out BrowserSession? session) ? session : null);

    public Task SaveAsync(Guid downloadId, BrowserSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessions[downloadId] = session;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        _sessions.TryRemove(downloadId, out _);
        return Task.CompletedTask;
    }
}
