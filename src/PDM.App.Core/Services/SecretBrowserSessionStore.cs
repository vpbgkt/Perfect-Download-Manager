using System.Text.Json;
using PDM.Core.Abstractions;
using PDM.Core.Models;
using PDM.Core.Serialization;
using PDM.Platform;

namespace PDM.App.Services;

/// <summary>
/// Keeps each sign-in download's <see cref="BrowserSession"/> in the platform <see cref="ISecretStore"/>
/// (DPAPI, current-user scope, on Windows), so the cookies are encrypted at rest and readable only by
/// this Windows user. One secret per download, named by the download's id.
/// </summary>
public sealed class SecretBrowserSessionStore : IBrowserSessionStore
{
    private readonly ISecretStore _secrets;

    public SecretBrowserSessionStore(ISecretStore secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    }

    private static string NameFor(Guid downloadId) => "browser-session/" + downloadId.ToString("N");

    public async Task<BrowserSession?> LoadAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        byte[]? data = await _secrets.LoadAsync(NameFor(downloadId), cancellationToken).ConfigureAwait(false);
        if (data is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(data, PdmCoreJsonContext.Default.BrowserSession);
        }
        catch (JsonException)
        {
            return null; // unreadable: treat as absent, like the secret store does
        }
    }

    public Task SaveAsync(Guid downloadId, BrowserSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(session, PdmCoreJsonContext.Default.BrowserSession);
        return _secrets.SaveAsync(NameFor(downloadId), data, cancellationToken);
    }

    public Task DeleteAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        _secrets.DeleteAsync(NameFor(downloadId), cancellationToken);
}
