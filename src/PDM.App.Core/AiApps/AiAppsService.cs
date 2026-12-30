using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PDM.AgentProtocol;
using PDM.Infrastructure;

namespace PDM.App.AiApps;

/// <summary>An app in the AI apps window.</summary>
/// <param name="Id">The connector's or the connection's id.</param>
/// <param name="Name">What the user calls it.</param>
/// <param name="Connector">How PDM connects it, or null for an app the user set up by hand.</param>
/// <param name="Connected">Its connection, or null when it is not connected.</param>
public sealed record AiAppEntry(string Id, string Name, AiAppConnector? Connector, ConnectedAiApp? Connected);

/// <summary>What the user pastes into an app PDM cannot connect by itself.</summary>
public sealed record AiAppManualSetup(string Json, string ClaudeCodeCommand);

/// <summary>
/// The AI apps feature as a whole: off until the user switches it on, and while it is off PDM listens to
/// nobody, downloads nothing for it and has no helper program on the disk.
/// </summary>
public sealed class AiAppsService : IAsyncDisposable
{
    private readonly DownloadManager _manager;
    private readonly AiPack _pack;
    private readonly ILogger _logger;
    private readonly string _pipeName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposing = new();
    private AiRequestHandler? _handler;
    private AiAppsPipeServer? _server;

    public AiAppsService(
        DownloadManager manager, AiAppsStore store, AiPack pack, IReadOnlyList<AiAppConnector> connectors,
        ILogger logger, string pipeName = AgentPipe.Name)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        Store = store ?? throw new ArgumentNullException(nameof(store));
        _pack = pack ?? throw new ArgumentNullException(nameof(pack));
        Connectors = connectors ?? throw new ArgumentNullException(nameof(connectors));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pipeName = pipeName;
    }

    public AiAppsStore Store { get; }

    public IReadOnlyList<AiAppConnector> Connectors { get; }

    /// <summary>The apps on this PC and the ones already connected.</summary>
    public IReadOnlyList<AiAppEntry> Entries
    {
        get
        {
            IReadOnlyList<ConnectedAiApp> connected = Store.Apps;
            IEnumerable<AiAppEntry> known = Connectors
                .Select(c => new AiAppEntry(c.Id, c.Name, c, connected.FirstOrDefault(a => a.Id == c.Id)))
                .Where(e => e.Connected is not null || e.Connector!.IsInstalled);
            IEnumerable<AiAppEntry> manual = connected
                .Where(a => Connectors.All(c => c.Id != a.Id))
                .Select(a => new AiAppEntry(a.Id, a.Name, null, a));
            return known.Concat(manual).ToArray();
        }
    }

    /// <summary>Loads the connected apps and, when the feature is on, starts listening.</summary>
    /// <param name="prompt">Asks the user. Needed before any app can download something.</param>
    public async Task StartAsync(IAiPrompt prompt)
    {
        _handler = new AiRequestHandler(_manager, Store, prompt, _logger);
        await Store.LoadAsync().ConfigureAwait(false);
        if (!Store.Enabled)
        {
            return;
        }

        Listen();
        try
        {
            await _pack.EnsureAsync(cancellationToken: _disposing.Token).ConfigureAwait(false);
        }
        catch (AiPackException ex)
        {
            _logger.LogInformation(ex, "The AI pack was not updated; the installed one stays in use.");
        }
        catch (OperationCanceledException)
        {
            return; // PDM is closing
        }

        if (Store.Enabled)
        {
            _pack.WriteAppPath(Environment.ProcessPath!);
        }
        else
        {
            _pack.Remove(); // switched off while the update was downloading
        }
    }

    /// <summary>Downloads the pack and starts listening.</summary>
    /// <exception cref="AiPackException">The pack could not be installed. The feature stays off.</exception>
    public async Task EnableAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _pack.EnsureAsync(progress, cancellationToken).ConfigureAwait(false);
            _pack.WriteAppPath(Environment.ProcessPath!);
            Listen();
            await Store.SetEnabledAsync(true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Disconnects every app, stops listening and removes the pack.</summary>
    /// <returns>Apps whose own settings still name PDM, because PDM could not change them.</returns>
    public async Task<IReadOnlyList<string>> DisableAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Store.SetEnabledAsync(false).ConfigureAwait(false);
            _handler?.WithdrawQuestions();
            if (_server is { } server)
            {
                _server = null;
                await server.DisposeAsync().ConfigureAwait(false);
            }

            var left = new List<string>();
            foreach (AiAppEntry entry in Entries.Where(e => e.Connected is not null))
            {
                if (!await DisconnectCoreAsync(entry).ConfigureAwait(false))
                {
                    left.Add(entry.Name);
                }
            }

            _pack.Remove();
            return left;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Gives an app its key and writes PDM into its settings.</summary>
    /// <exception cref="AiAppConnectException">The app's settings could not be changed.</exception>
    public async Task ConnectAsync(AiAppConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string key = await Store.AddAsync(connector.Id, connector.Name).ConfigureAwait(false);
            try
            {
                await connector.ConnectAsync(_pack.HelperPath, key).ConfigureAwait(false);
            }
            catch (AiAppConnectException)
            {
                await Store.RemoveAsync(connector.Id).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes a key for an app PDM cannot connect by itself. The user pastes the result into it.</summary>
    public async Task<AiAppManualSetup> ConnectManuallyAsync(string name)
    {
        string key = await Store.AddAsync("app-" + Guid.NewGuid().ToString("N"), AiAppRules.Clean(name.Trim())).ConfigureAwait(false);
        var json = new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["perfectdm"] = JsonAppConnector.Entry(_pack.HelperPath, key, addType: false) }
        };
        string command = "claude " + string.Join(' ', ClaudeCodeConnector.AddArguments(_pack.HelperPath, key)
            .Select(argument => argument.Contains(' ') ? $"\"{argument}\"" : argument));
        return new AiAppManualSetup(JsonAppConnector.Write(json), command);
    }

    /// <summary>Makes the app's key useless at once, then takes PDM out of its settings.</summary>
    /// <returns>False when the app's settings still name PDM.</returns>
    public async Task<bool> DisconnectAsync(AiAppEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await DisconnectCoreAsync(entry).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Lets an app save in a folder the user picked, and below it, without asking. PDM still asks about programs
    /// and hidden folders.
    /// </summary>
    /// <returns>False when AI apps may never save there, or PDM would ask about it anyway.</returns>
    public async Task<bool> AllowFolderAsync(string appId, string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!AiAppRules.TryResolveFolder(folder, out string resolved) || AiAppRules.HasHiddenPart(resolved))
        {
            return false;
        }

        await Store.SetFolderAsync(appId, resolved, allowed: true).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> DisconnectCoreAsync(AiAppEntry entry)
    {
        await Store.RemoveAsync(entry.Id).ConfigureAwait(false);
        _handler?.WithdrawQuestions(entry.Id);
        if (entry.Connector is null)
        {
            return false; // only the user knows where they pasted it
        }

        try
        {
            await entry.Connector.DisconnectAsync().ConfigureAwait(false);
            return true;
        }
        catch (AiAppConnectException ex)
        {
            _logger.LogWarning(ex, "PDM could not be taken out of the settings of {App}.", entry.Name);
            return false;
        }
    }

    private void Listen()
    {
        AiRequestHandler handler = _handler ?? throw new InvalidOperationException("Call StartAsync first.");
        _server ??= new AiAppsPipeServer(handler.HandleAsync, _logger, _pipeName);
    }

    public async ValueTask DisposeAsync()
    {
        await _disposing.CancelAsync().ConfigureAwait(false);
        _handler?.WithdrawQuestions();
        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }
    }
}
