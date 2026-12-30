using Microsoft.Extensions.Logging;
using PDM.App.Services;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.Licensing;
using PDM.Platform;

namespace PDM.App.Avalonia.Tests;

/// <summary>A host with a real (idle) download manager, enough for the main window to bind.</summary>
internal sealed class StubHost : IAppHost
{
    public StubHost(string root)
    {
        var client = new HttpClient();
        var engine = new DownloadEngine(new RemoteFileInspector(client),
            new JsonSidecarStateStore(Path.Combine(root, "state")), client);
        var repository = new SqliteDownloadRepository(Path.Combine(root, "pdm.db"));
        repository.InitializeAsync().GetAwaiter().GetResult();
        Repository = repository;
        Settings = new AppSettings { DefaultDownloadDirectory = root, BrowserExtensionConnected = true };
        DownloadManager = new DownloadManager(engine, repository, Settings);
    }

    public string? ExpectedCaption => License.Status switch
    {
        LicenseStatus.Community => "Join the PDM channel",
        LicenseStatus.Expired => "Upgrade for full speed",
        _ => null
    };

    public LicenseSnapshot License { get; set; }
    public AppSettings Settings { get; }
    public SqliteDownloadRepository Repository { get; }
    public DownloadManager DownloadManager { get; }
    public RefreshCoordinator RefreshCoordinator { get; } = new();
    public ILoggerFactory LoggerFactory => throw new NotSupportedException();
    public INotifier Notifications => throw new NotSupportedException();
    public LicenseService LicenseService => throw new NotSupportedException();
    public JsonSettingsStore SettingsStore => throw new NotSupportedException();
    public HttpClientProvider HttpClientProvider => throw new NotSupportedException();
    public IArchiveExtractor ArchiveExtractor => throw new NotSupportedException();
    public event Action BrowserExtensionConnected { add { } remove { } }
    public void MarkBrowserExtensionConnected() { }
}
