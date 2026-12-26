using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PDM.AgentProtocol;
using PDM.App.AiApps;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.Platform;

namespace PDM.App.Tests.AiApps;

/// <summary>PDM's real download manager and request handler, with a pretend internet and a pretend user.</summary>
internal sealed class AiFixture : IAsyncDisposable
{
    public const string Link = "https://files.example/get/data.zip?token=private-code";

    public string Root { get; } = Directory.CreateTempSubdirectory("pdm-ai-").FullName;
    public PretendInternet Internet { get; } = new();
    public PretendUser User { get; } = new();
    public AppSettings Settings { get; }
    public AiAppsStore Store { get; }
    public DownloadManager Manager { get; private set; } = null!;
    public AiRequestHandler Handler { get; private set; } = null!;

    private AiFixture()
    {
        Settings = new AppSettings { DefaultDownloadDirectory = Path.Combine(Root, "Downloads"), ShowNotifications = false };
        Store = new AiAppsStore(new MemorySecrets(), NullLogger.Instance);
    }

    public static async Task<AiFixture> CreateAsync()
    {
        var fixture = new AiFixture();
        await fixture.StartPdmAsync();
        return fixture;
    }

    /// <summary>Starts PDM, or starts it again with what the last run saved.</summary>
    public async Task StartPdmAsync()
    {
        if (Manager is not null)
        {
            await Manager.DisposeAsync();
        }

        // Any use of the ordinary client by a download from an AI app is a mistake, and fails the test.
        var ordinary = new HttpClient(new Unreachable());
        var guarded = new HttpClient(new PublicOnlyHandler(Internet, Internet, Internet.ResolveAsync));
        var engine = new DownloadEngine(new RemoteFileInspector(ordinary),
            new JsonSidecarStateStore(Path.Combine(Root, "state")), ordinary, publicOnlyClient: guarded);
        Manager = new DownloadManager(engine, new SqliteDownloadRepository(Path.Combine(Root, "downloads.db")), Settings);
        await Manager.InitializeAsync();
        Handler = new AiRequestHandler(Manager, Store, User, NullLogger.Instance);
    }

    public Task<string> ConnectAsync(string id = "cursor", string name = "Cursor") => Store.AddAsync(id, name);

    public Task<AgentReply> SendAsync(string key, string action, string? id = null, int wait = 0) =>
        Handler.HandleAsync(new AgentRequest { Key = key, Action = action, Id = id, WaitSeconds = wait });

    public Task<AgentReply> AddAsync(
        string key, string link = Link, string? folder = null, string? sha256 = null, string? name = null, int wait = 20) =>
        Handler.HandleAsync(new AgentRequest
        {
            Key = key, Action = AgentAction.Add, Link = link, Folder = folder, Sha256 = sha256, FileName = name, WaitSeconds = wait
        });

    /// <summary>Follows a download until nothing more happens to it.</summary>
    public async Task<AgentDownload> FinishAsync(string key, AgentReply reply)
    {
        Assert.Null(reply.Error);
        AgentDownload download = reply.Download!;
        for (int i = 0; i < 100 && !AgentStatus.IsFinal(download.Status); i++)
        {
            download = (await SendAsync(key, AgentAction.Get, download.Id, wait: 5)).Download!;
        }

        return download;
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The ordinary client was used for an AI app.");
    }
}

/// <summary>Serves files by link. Knows no other computer, and one router on the home network.</summary>
internal sealed class PretendInternet : HttpMessageHandler
{
    public byte[] Content { get; set; } = RandomNumberGenerator.GetBytes(50_000);
    public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Content));

    /// <summary>File name the site gives, or null for the one in the link.</summary>
    public string? FileName { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";

    /// <summary>Size the site claims when asked about a file, or null for the real one.</summary>
    public long? ClaimedSize { get; set; }
    public Dictionary<string, string> Redirects { get; } = [];
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>While set, files stop arriving after the first bytes, so a download stays unfinished.</summary>
    public bool Hold { get; set; }

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Task.FromResult<IPAddress[]>([IPAddress.Parse(host switch
        {
            "localhost" => "127.0.0.1",
            "router.example" => "192.168.1.1",
            _ => "93.184.216.34"
        })]);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string link = request.RequestUri!.AbsoluteUri;
        Requests.Enqueue(link);
        if (Redirects.TryGetValue(link, out string? to))
        {
            return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };
        }

        long from = request.Headers.Range?.Ranges.First().From ?? 0;
        long until = request.Headers.Range?.Ranges.First().To ?? Content.Length - 1;
        bool probe = until == 0;
        if (Hold && !probe)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(Content, (int)from, (int)(until - from + 1))
        };
        response.Content.Headers.ContentRange = new(from, until, ClaimedSize ?? Content.Length);
        response.Content.Headers.ContentType = new(ContentType);
        if (FileName is not null)
        {
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition",
                $"attachment; filename*=UTF-8''{Uri.EscapeDataString(FileName)}");
        }

        return response;
    }
}

/// <summary>Answers PDM's questions the way a test says, and keeps them.</summary>
internal sealed class PretendUser : IAiPrompt
{
    public ConcurrentQueue<AiPrompt> Questions { get; } = new();
    public Func<AiPrompt, Task<AiPromptAnswer>> Answer { get; set; } = _ => Task.FromResult(new AiPromptAnswer(true));

    public Task<AiPromptAnswer> AskAsync(AiPrompt prompt, CancellationToken cancellationToken)
    {
        Questions.Enqueue(prompt);
        return Answer(prompt).WaitAsync(cancellationToken);
    }
}

internal sealed class MemorySecrets : ISecretStore
{
    private readonly ConcurrentDictionary<string, byte[]> _all = new();

    public Task<byte[]?> LoadAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_all.GetValueOrDefault(name));

    public Task SaveAsync(string name, byte[] data, CancellationToken cancellationToken = default)
    {
        _all[name] = data;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_all.TryRemove(name, out _));
}
