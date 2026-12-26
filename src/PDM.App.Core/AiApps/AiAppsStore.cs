using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PDM.Platform;

namespace PDM.App.AiApps;

/// <summary>The connected AI apps and what they did, kept encrypted.</summary>
public sealed class AiAppsStore
{
    private const string SecretName = "ai-apps";
    private const int MaxActivity = 200;

    private readonly ISecretStore _secrets;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private AiAppsState _state = new();

    public AiAppsStore(ISecretStore secrets, ILogger logger, TimeProvider? time = null)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Apps or activity changed. Raised on any thread.</summary>
    public event Action? Changed;

    public bool Enabled
    {
        get { lock (_gate) { return _state.Enabled; } }
    }

    public IReadOnlyList<ConnectedAiApp> Apps
    {
        get { lock (_gate) { return _state.Apps.ToArray(); } }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<AiActivity> Activity
    {
        get { lock (_gate) { return Enumerable.Reverse(_state.Activity).ToArray(); } }
    }

    public async Task LoadAsync()
    {
        if (await _secrets.LoadAsync(SecretName).ConfigureAwait(false) is not { } saved)
        {
            return;
        }

        try
        {
            AiAppsState state = JsonSerializer.Deserialize(saved, AiAppsJson.Default.AiAppsState) ?? new AiAppsState();
            lock (_gate)
            {
                _state = state;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "The connected AI apps could not be read; they need to be connected again.");
        }
    }

    /// <summary>The app a key belongs to, or null.</summary>
    internal ConnectedAiApp? Find(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        byte[] hash = Encoding.ASCII.GetBytes(Hash(key));
        return Apps.FirstOrDefault(app =>
            CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(app.KeyHash)));
    }

    public Task SetEnabledAsync(bool enabled) => ChangeAsync(state => state.Enabled = enabled);

    /// <summary>Adds an app, or gives a connected one a new key, and returns the key.</summary>
    internal async Task<string> AddAsync(string id, string name)
    {
        string key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await ChangeAsync(state =>
        {
            ConnectedAiApp? before = state.Apps.Find(app => app.Id == id);
            state.Apps.RemoveAll(app => app.Id == id);
            state.Apps.Add(new ConnectedAiApp
            {
                Id = id,
                Name = name,
                KeyHash = Hash(key),
                Connected = _time.GetUtcNow(),
                Folders = before?.Folders ?? []
            });
        }).ConfigureAwait(false);
        return key;
    }

    public Task RemoveAsync(string id) => ChangeAsync(state => state.Apps.RemoveAll(app => app.Id == id));

    /// <summary>Lets an app save below <paramref name="folder"/> without asking, or takes that back.</summary>
    public Task SetFolderAsync(string id, string folder, bool allowed) => ChangeAsync(state =>
    {
        if (state.Apps.Find(app => app.Id == id) is { } app)
        {
            string[] others = app.Folders
                .Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)).ToArray();
            app.Folders = allowed ? [.. others, folder] : others;
        }
    });

    internal Task LogAsync(ConnectedAiApp app, string text) => ChangeAsync(state =>
    {
        state.Activity.Add(new AiActivity(_time.GetUtcNow(), app.Name, text));
        if (state.Activity.Count > MaxActivity)
        {
            state.Activity.RemoveRange(0, state.Activity.Count - MaxActivity);
        }
    });

    public Task ClearActivityAsync() => ChangeAsync(state => state.Activity.Clear());

    private async Task ChangeAsync(Action<AiAppsState> change)
    {
        lock (_gate)
        {
            change(_state);
        }

        // Saved one at a time, each save writing the state as it is then, so the last one is always complete.
        await _saving.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[] data;
            lock (_gate)
            {
                data = JsonSerializer.SerializeToUtf8Bytes(_state, AiAppsJson.Default.AiAppsState);
            }

            await _secrets.SaveAsync(SecretName, data).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In effect until PDM closes; the next change saves it again.
            _logger.LogWarning(ex, "The AI apps settings could not be saved.");
        }
        finally
        {
            _saving.Release();
        }

        Changed?.Invoke();
    }

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
