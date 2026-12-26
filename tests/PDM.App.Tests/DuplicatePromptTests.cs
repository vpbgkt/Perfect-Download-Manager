using PDM.App.Services;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.TestSupport;

namespace PDM.App.Tests;

/// <summary>A new copy of a file the user already has goes to the folder they picked for it.</summary>
public sealed class DuplicatePromptTests : IAsyncLifetime
{
    private static readonly Uri Link = new("https://server.test/file.zip");

    private readonly string _root = Directory.CreateTempSubdirectory("pdm-dup-").FullName;
    private DownloadManager _manager = null!;

    public async Task InitializeAsync()
    {
        var client = new HttpClient(new InMemoryHttpHandler(new byte[4096], supportsRanges: true) { FileName = "file.zip" });
        var engine = new DownloadEngine(new RemoteFileInspector(client),
            new JsonSidecarStateStore(Path.Combine(_root, "state")), client);
        var repository = new SqliteDownloadRepository(Path.Combine(_root, "downloads.db"));
        await repository.InitializeAsync();
        _manager = new DownloadManager(engine, repository, new AppSettings
        {
            DefaultDownloadDirectory = Path.Combine(_root, "Downloads"),
            AutoStartAddedDownloads = false
        });
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(null, null, "Downloads/Compressed")] // the default folder for a .zip
    [InlineData("chosen", null, "chosen")] // picked in the Add dialog before the duplicate was found
    [InlineData("chosen", "picked", "picked")] // changed again in the duplicate prompt
    public async Task New_copy_goes_to_the_chosen_folder(string? before, string? inPrompt, string expected)
    {
        ManagedDownload existing = await _manager.AddAsync(Link, saveForLater: true);
        var duplicate = new DuplicateInfo(DuplicateKind.AlreadyDownloaded, existing);
        var view = new FakeView(new DuplicateAnswer(DuplicateChoice.Primary, Full(inPrompt)));

        await DuplicatePrompt.HandleAsync(view, _manager, duplicate, Link, referrer: null, probedInfo: null,
            reveal: null, directory: Full(before));

        ManagedDownload copy = _manager.Downloads.Single(d => d.Id != existing.Id);
        Assert.Equal(Full(expected), Path.GetDirectoryName(copy.State.DestinationPath));
        Assert.Equal(Full(before ?? "Downloads/Compressed"), view.ShownFolder);
    }

    private string? Full(string? relative) =>
        relative is null ? null : Path.GetFullPath(Path.Combine(_root, relative));

    private sealed class FakeView(DuplicateAnswer answer) : IDuplicatePromptView
    {
        public string? ShownFolder { get; private set; }

        public Task<DuplicateAnswer> ShowAsync(DuplicatePromptCopy copy, string newCopyFolder)
        {
            ShownFolder = newCopyFolder;
            return Task.FromResult(answer);
        }
    }
}
