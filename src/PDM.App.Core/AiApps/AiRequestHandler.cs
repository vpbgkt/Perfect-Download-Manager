using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PDM.AgentProtocol;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Infrastructure;

namespace PDM.App.AiApps;

/// <summary>
/// Carries out what connected AI apps ask, within the rules in docs/plans/AI-CONNECTOR.md: the user decides
/// in PDM's own window, an app sees only the downloads it asked for, and full links never go back to it.
/// Nothing here trusts the helper program: it only passes messages on.
/// </summary>
public sealed class AiRequestHandler
{
    private const int MaxOpenQuestions = 5;
    private const int MaxUnfinished = 50;
    private const int MaxListed = 50;

    /// <summary>How much an app may start in a day without asking, so a loop cannot fill the disk.</summary>
    internal const long AutomaticBytesPerDay = 100L << 30;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeStaysFresh = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan QuietAfterDeclines = TimeSpan.FromMinutes(10);

    private readonly DownloadManager _manager;
    private readonly AiAppsStore _store;
    private readonly IAiPrompt _prompt;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, Question> _questions = new();
    private readonly ConcurrentDictionary<string, Usage> _usage = new();
    private readonly SemaphoreSlim _oneQuestionAtATime = new(1, 1);

    public AiRequestHandler(
        DownloadManager manager, AiAppsStore store, IAiPrompt prompt, ILogger logger, TimeProvider? time = null)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    public async Task<AgentReply> HandleAsync(AgentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Version != AgentPipe.Version)
        {
            return AgentReply.Failed(AgentError.Outdated,
                "PDM and its AI apps helper are different versions. Ask the user to restart PDM.");
        }

        if (_store.Find(request.Key) is not { } app)
        {
            return AgentReply.Failed(AgentError.NotConnected,
                "This app is not connected to PDM. In PDM, open More > AI apps and choose Connect.");
        }

        long started = _time.GetTimestamp();
        TimeSpan wait = TimeSpan.FromSeconds(Math.Clamp(request.WaitSeconds, 0, AgentPipe.MaxWaitSeconds));
        TimeSpan WaitLeft() => TimeSpan.FromTicks(Math.Max(0, (wait - _time.GetElapsedTime(started)).Ticks));

        Usage usage = _usage.GetOrAdd(app.Id, _ => new Usage());
        bool usesNetwork = request.Action is AgentAction.Check or AgentAction.Add;
        if (!usage.TryAcquire(_time.GetUtcNow(), usesNetwork))
        {
            return AgentReply.Failed(AgentError.TooMany, "Too many requests. Wait a minute and try again.");
        }

        switch (request.Action)
        {
            case AgentAction.Check:
                return await CheckAsync(request, cancellationToken).ConfigureAwait(false);

            case AgentAction.Add:
                return await AddAsync(app, usage, request, WaitLeft, cancellationToken).ConfigureAwait(false);

            case AgentAction.List:
                return new AgentReply { Downloads = List(app) };

            case AgentAction.Get or AgentAction.Pause or AgentAction.Resume or AgentAction.Cancel:
                if (!Guid.TryParse(request.Id, out Guid id) || Describe(app, id) is not { } download)
                {
                    return AgentReply.Failed(AgentError.NotFound,
                        "This app has no download with that id. The user may have removed it from PDM.");
                }

                return request.Action switch
                {
                    AgentAction.Get => await FollowAsync(app, id, download, WaitLeft, cancellationToken).ConfigureAwait(false),
                    AgentAction.Pause => await PauseAsync(app, id, download).ConfigureAwait(false),
                    AgentAction.Resume => await ResumeAsync(app, id, download).ConfigureAwait(false),
                    _ => await CancelAsync(app, id, download).ConfigureAwait(false)
                };

            default:
                return AgentReply.Failed(AgentError.BadRequest, "PDM does not know this request.");
        }
    }

    private async Task<AgentReply> CheckAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        if (!AiAppRules.TryParseLink(request.Link, out Uri link))
        {
            return BadLink();
        }

        (RemoteFileInfo? info, AgentReply? refusal) = await ProbeAsync(link, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return refusal!;
        }

        string name = AiAppRules.FileName(null, info.SuggestedFileName);
        return new AgentReply
        {
            Link = new AgentLink
            {
                FileName = name,
                Site = info.EffectiveUrl.IdnHost,
                SizeBytes = info.TotalBytes,
                ContentType = info.ContentType is { } type ? AiAppRules.Clean(type) : null,
                IsProgram = AiAppRules.IsProgram(name)
            }
        };
    }

    private async Task<AgentReply> AddAsync(
        ConnectedAiApp app, Usage usage, AgentRequest request, Func<TimeSpan> waitLeft, CancellationToken cancellationToken)
    {
        if (!AiAppRules.TryParseLink(request.Link, out Uri link))
        {
            return BadLink();
        }

        if (!AiAppRules.TryParseSha256(request.Sha256, out string? sha256))
        {
            return AgentReply.Failed(AgentError.BadRequest, "sha256 must be 64 hexadecimal digits.");
        }

        string? folder = null;
        if (!string.IsNullOrWhiteSpace(request.Folder) && !AiAppRules.TryResolveFolder(request.Folder, out folder))
        {
            return AgentReply.Failed(AgentError.FolderNotAllowed,
                "PDM does not let AI apps save there. Give the full path of an ordinary folder on this PC, " +
                "or leave the folder out.");
        }

        // An AI that is unsure whether its request went through asks again. That is the same download.
        if (FindSame(app, link, folder, sha256) is { } same)
        {
            return new AgentReply { Download = same };
        }

        if (usage.IsQuiet(_time.GetUtcNow()))
        {
            return AgentReply.Failed(AgentError.TooMany,
                "The user declined several downloads in a row, so PDM is not asking again for a few minutes.");
        }

        if (_questions.Values.Count(q => q.App.Id == app.Id && q.Status == AgentStatus.WaitingForUser) >= MaxOpenQuestions)
        {
            return AgentReply.Failed(AgentError.TooMany, "The user still has to answer earlier downloads.");
        }

        if (OwnDownloads(app).Count(d => !AgentStatus.IsFinal(StatusOf(d.State.Status))) >= MaxUnfinished)
        {
            return AgentReply.Failed(AgentError.TooMany, "This app has too many unfinished downloads.");
        }

        (RemoteFileInfo? info, AgentReply? refusal) = await ProbeAsync(link, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            await _store.LogAsync(app, $"Asked for a file from {link.IdnHost}: {refusal!.Message}").ConfigureAwait(false);
            return refusal;
        }

        string name = AiAppRules.FileName(request.FileName, info.SuggestedFileName);
        string target = folder ?? _manager.ResolveDefaultFolder(link, name, info);
        bool isProgram = AiAppRules.IsProgram(name);
        bool canBeAutomatic = !isProgram && !AiAppRules.HasHiddenPart(target);
        var question = new Question(app, Guid.NewGuid(), link, name, info, folder, target, sha256, _time.GetUtcNow());

        if (canBeAutomatic && app.Folders.Any(allowed => AiAppRules.IsInside(target, allowed)) &&
            usage.TryUseAutomatic(_time.GetUtcNow(), info.TotalBytes ?? 0))
        {
            await StartAsync(question, null, "started without asking, as you allowed").ConfigureAwait(false);
            return new AgentReply { Download = Describe(app, question.Id) ?? question.Describe() };
        }

        Forget(q => AgentStatus.IsFinal(q.Status) && _time.GetUtcNow() - q.Asked > TimeSpan.FromHours(1));
        _questions[question.Id] = question;

        // "Don't ask again" covers the folder the app named, or the whole download folder when it named none.
        string? rememberFolder = !canBeAutomatic ? null
            : folder ?? (AiAppRules.IsInside(target, _manager.DownloadsRoot) ? _manager.DownloadsRoot : target);
        var prompt = new AiPrompt(app.Name, name, info.EffectiveUrl.IdnHost,
            string.Equals(info.EffectiveUrl.IdnHost, link.IdnHost, StringComparison.OrdinalIgnoreCase) ? null : link.IdnHost,
            info.TotalBytes, target, folder is not null, isProgram, sha256 is not null,
            info.EffectiveUrl.Scheme == Uri.UriSchemeHttps, rememberFolder);

        Task answered = Task.Run(() => AskAsync(question, usage, prompt), CancellationToken.None);
        await Task.WhenAny(answered, Task.Delay(waitLeft(), _time, cancellationToken)).ConfigureAwait(false);
        return new AgentReply { Download = Describe(app, question.Id) ?? question.Describe() };
    }

    private async Task AskAsync(Question question, Usage usage, AiPrompt prompt)
    {
        ConnectedAiApp app = question.App;
        try
        {
            AiPromptAnswer answer;
            using var timeout = new CancellationTokenSource(QuestionTimeout, _time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, question.Withdrawn.Token);
            await _oneQuestionAtATime.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                answer = await _prompt.AskAsync(prompt, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                _oneQuestionAtATime.Release();
            }

            usage.Answered(_time.GetUtcNow(), answer.Accepted, QuietAfterDeclines);
            if (!answer.Accepted)
            {
                question.End(AgentStatus.Declined, "The user declined this download.");
                await _store.LogAsync(app, $"{question.What}: you declined").ConfigureAwait(false);
                return;
            }

            if (_store.Apps.All(a => a.Id != app.Id))
            {
                question.End(AgentStatus.Declined, "The user disconnected this app.");
                return;
            }

            if (answer.Remember && prompt.RememberFolder is { } remember)
            {
                await _store.SetFolderAsync(app.Id, remember, allowed: true).ConfigureAwait(false);
            }

            await StartAsync(question, answer.Folder, "you allowed it").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (question.Withdrawn.IsCancellationRequested)
            {
                question.End(AgentStatus.Canceled, null);
                await _store.LogAsync(app, $"{question.What}: the app took it back").ConfigureAwait(false);
            }
            else
            {
                question.End(AgentStatus.Declined, "The user did not answer in time.");
                await _store.LogAsync(app, $"{question.What}: not answered").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Asking about a download from an AI app failed.");
            question.End(AgentStatus.Failed, "PDM could not start this download.");
        }
    }

    /// <summary>Adds the download the user agreed to.</summary>
    private async Task StartAsync(Question question, string? chosenFolder, string how)
    {
        try
        {
            RemoteFileInfo info = question.Info;
            if (_time.GetUtcNow() - question.Asked > ProbeStaysFresh)
            {
                // The answer took a while and links on file sites expire, so ask the site again. It must
                // still be the file the user said yes to.
                using var timeout = new CancellationTokenSource(ProbeTimeout);
                info = await _manager.InspectForAppAsync(question.Link, timeout.Token).ConfigureAwait(false);
                if (info.TotalBytes != question.Info.TotalBytes || info.IsLikelyWebPage)
                {
                    question.End(AgentStatus.Failed, "The site offers a different file now than the one the user allowed.");
                    await _store.LogAsync(question.App, $"{question.What}: stopped, the site changed the file").ConfigureAwait(false);
                    return;
                }
            }

            await _manager.AddAsync(question.Link, chosenFolder ?? question.Folder, question.FileName,
                startImmediately: true, overwritePolicy: OverwritePolicy.Rename, probedInfo: info,
                app: new AppDownloadRequest(question.App.Id, question.Id, question.Sha256)).ConfigureAwait(false);

            if (question.Withdrawn.IsCancellationRequested)
            {
                await _manager.CancelAsync(question.Id).ConfigureAwait(false); // taken back while it was being added
                return;
            }

            // From here on the manager's download answers for this id. Kept to know that the app named the
            // folder itself, unless the user picked another one.
            question.End(AgentStatus.Queued, null);
            question.AppKnowsFolder = question.Folder is not null && chosenFolder is null;
            await _store.LogAsync(question.App, $"{question.What}: {how}").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DownloadException or LikelyWebPageException or HttpRequestException
                                       or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "A download from an AI app could not start.");
            question.End(AgentStatus.Failed, ex switch
            {
                UnauthorizedAccessException => "Windows does not let PDM save in that folder.",
                DownloadException => SafeReason(ex.Message),
                IOException => "PDM could not write to that folder.",
                _ => "The site did not give PDM the file."
            });
            await _store.LogAsync(question.App, $"{question.What}: could not start").ConfigureAwait(false);
        }
    }

    private async Task<(RemoteFileInfo? Info, AgentReply? Refusal)> ProbeAsync(Uri link, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            RemoteFileInfo info = await _manager.InspectForAppAsync(link, timeout.Token).ConfigureAwait(false);
            return info.IsLikelyWebPage
                ? (null, AgentReply.Failed(AgentError.WebPage,
                    "This link opens a web page, not a file. It may need the user to sign in. " +
                    "Find the direct link, or give the user the link to open in their browser."))
                : (info, null);
        }
        catch (LinkNotAllowedException ex)
        {
            return (null, AgentReply.Failed(AgentError.LinkNotAllowed, ex.Message));
        }
        catch (HttpRequestException ex)
        {
            return (null, AgentReply.Failed(AgentError.LinkFailed, ex.StatusCode is { } status
                ? $"The site answered with error {(int)status}."
                : "PDM could not reach the site."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, AgentReply.Failed(AgentError.LinkFailed, "The site took too long to answer."));
        }
    }

    private async Task<AgentReply> FollowAsync(
        ConnectedAiApp app, Guid id, AgentDownload download, Func<TimeSpan> waitLeft, CancellationToken cancellationToken)
    {
        string before = download.Status;
        AgentDownload? now = download;
        while (now is not null && now.Status == before && !AgentStatus.IsFinal(before) && waitLeft() > TimeSpan.Zero)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), _time, cancellationToken).ConfigureAwait(false);
            now = Describe(app, id);
        }

        return now is null
            ? AgentReply.Failed(AgentError.NotFound, "The user removed this download from PDM.")
            : new AgentReply { Download = now };
    }

    private async Task<AgentReply> PauseAsync(ConnectedAiApp app, Guid id, AgentDownload download)
    {
        if (download.Status is not (AgentStatus.Queued or AgentStatus.Downloading or AgentStatus.Paused))
        {
            return NotPossible(download, "paused");
        }

        await _manager.PauseAsync(id).ConfigureAwait(false);
        await _store.LogAsync(app, $"Paused {download.FileName}").ConfigureAwait(false);
        return new AgentReply { Download = Describe(app, id) ?? download };
    }

    private async Task<AgentReply> ResumeAsync(ConnectedAiApp app, Guid id, AgentDownload download)
    {
        if (!_manager.Downloads.Any(d => d.Id == id) || download.Status is AgentStatus.Completed or AgentStatus.Canceled)
        {
            return NotPossible(download, "resumed");
        }

        await _manager.ResumeAsync(id).ConfigureAwait(false);
        await _store.LogAsync(app, $"Resumed {download.FileName}").ConfigureAwait(false);
        return new AgentReply { Download = Describe(app, id) ?? download };
    }

    private async Task<AgentReply> CancelAsync(ConnectedAiApp app, Guid id, AgentDownload download)
    {
        ManagedDownload? managed = OwnDownloads(app).FirstOrDefault(d => d.Id == id);
        if (managed is null && download.Status == AgentStatus.WaitingForUser &&
            _questions.TryGetValue(id, out Question? question))
        {
            question.Withdrawn.Cancel();
            question.End(AgentStatus.Canceled, null);
            return new AgentReply { Download = question.Describe() };
        }

        if (managed is null || AgentStatus.IsFinal(download.Status) && download.Status != AgentStatus.Failed)
        {
            return NotPossible(download, "canceled");
        }

        // Not CancelAsync's own deletion: that also deletes a file at the final path, and an AI app must
        // never be able to delete a file the user could have put there.
        await _manager.CancelAsync(id).ConfigureAwait(false);
        if (managed.State.Status == DownloadStatus.Canceled)
        {
            try
            {
                File.Delete(managed.State.DestinationPath + DownloadWorker.PartSuffix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The unfinished file of a canceled download is still in use.");
            }
        }

        await _store.LogAsync(app, $"Canceled {download.FileName}").ConfigureAwait(false);
        return new AgentReply { Download = Describe(app, id) ?? download };
    }

    private static AgentReply NotPossible(AgentDownload download, string what) =>
        AgentReply.Failed(AgentError.NotPossible,
            $"This download cannot be {what}: its status is {download.Status}.");

    private static AgentReply BadLink() =>
        AgentReply.Failed(AgentError.BadRequest, "link must be a full http or https link.");

    private IEnumerable<ManagedDownload> OwnDownloads(ConnectedAiApp app) =>
        _manager.Downloads.Where(d => d.State.RequestedByApp == app.Id);

    private List<AgentDownload> List(ConnectedAiApp app)
    {
        ManagedDownload[] downloads = OwnDownloads(app).ToArray();
        var known = downloads.Select(d => d.Id).ToHashSet();
        return downloads.Select(d => (d.State.CreatedUtc, Download: Describe(app, d)))
            .Concat(_questions.Values.Where(q => q.App.Id == app.Id && !known.Contains(q.Id))
                .Select(q => (CreatedUtc: q.Asked, Download: q.Describe())))
            .OrderByDescending(entry => entry.CreatedUtc)
            .Take(MaxListed)
            .Select(entry => entry.Download)
            .ToList();
    }

    /// <summary>The app's download or open question with this id, or null when it has none.</summary>
    private AgentDownload? Describe(ConnectedAiApp app, Guid id)
    {
        if (OwnDownloads(app).FirstOrDefault(d => d.Id == id) is { } managed)
        {
            return Describe(app, managed);
        }

        // Queued without a download means the user removed it from PDM since.
        return _questions.TryGetValue(id, out Question? question) && question.App.Id == app.Id &&
               question.Status != AgentStatus.Queued
            ? question.Describe()
            : null;
    }

    private AgentDownload Describe(ConnectedAiApp app, ManagedDownload managed)
    {
        DownloadState state = managed.State;
        string status = StatusOf(state.Status);
        long done = state.BytesDownloaded;
        string folder = Path.GetDirectoryName(state.DestinationPath) ?? string.Empty;
        bool knowsFolder = _questions.TryGetValue(managed.Id, out Question? question) && question.AppKnowsFolder ||
                           app.Folders.Any(allowed => AiAppRules.IsInside(folder, allowed));
        bool completed = status == AgentStatus.Completed;
        bool mismatch = status == AgentStatus.Failed && state.ErrorMessage == DownloadWorker.ChecksumMismatchMessage;

        return new AgentDownload
        {
            Id = managed.Id.ToString("N"),
            FileName = AiAppRules.Clean(managed.FileName),
            Site = SiteOf(state.EffectiveUrl),
            Status = status,
            Message = status == AgentStatus.Failed ? SafeReason(state.ErrorMessage)
                : completed && !knowsFolder ? "Saved in the folder the user chose in PDM."
                : null,
            SizeBytes = state.TotalBytes,
            DownloadedBytes = done,
            Percent = state.TotalBytes is > 0 and var total ? Math.Round(100d * done / total, 1) : null,
            BytesPerSecond = status == AgentStatus.Downloading && managed.LatestProgress is { } progress
                ? (long)progress.BytesPerSecond
                : null,
            Checksum = state.RequiredSha256 is null ? null
                : completed ? "matches"
                : mismatch ? "does_not_match"
                : null,
            SavedTo = completed && knowsFolder ? state.DestinationPath : null
        };
    }

    private AgentDownload? FindSame(ConnectedAiApp app, Uri link, string? folder, string? sha256)
    {
        ManagedDownload? managed = OwnDownloads(app).FirstOrDefault(d =>
            d.State.SourceUrl == link.AbsoluteUri && d.State.RequiredSha256 == sha256 &&
            d.State.Status is not (DownloadStatus.Failed or DownloadStatus.Canceled) &&
            (d.State.Status != DownloadStatus.Completed || File.Exists(d.State.DestinationPath)) &&
            (folder is null || string.Equals(
                Path.GetDirectoryName(d.State.DestinationPath), folder, StringComparison.OrdinalIgnoreCase)));
        if (managed is not null)
        {
            return Describe(app, managed);
        }

        return _questions.Values.FirstOrDefault(q =>
            q.App.Id == app.Id && q.Status == AgentStatus.WaitingForUser && q.Link == link && q.Sha256 == sha256 &&
            string.Equals(q.Folder, folder, StringComparison.OrdinalIgnoreCase))?.Describe();
    }

    /// <summary>Takes back the open questions of an app that was disconnected, or of all apps.</summary>
    public void WithdrawQuestions(string? appId = null)
    {
        foreach (Question question in _questions.Values)
        {
            if ((appId is null || question.App.Id == appId) && question.Status == AgentStatus.WaitingForUser)
            {
                question.Withdrawn.Cancel();
            }
        }
    }

    private void Forget(Func<Question, bool> which)
    {
        foreach (Question question in _questions.Values.Where(which))
        {
            _questions.TryRemove(question.Id, out _);
        }
    }

    private static string StatusOf(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => AgentStatus.Queued,
        DownloadStatus.Paused => AgentStatus.Paused,
        DownloadStatus.Assembling or DownloadStatus.Verifying => AgentStatus.Checking,
        DownloadStatus.Completed => AgentStatus.Completed,
        DownloadStatus.Failed => AgentStatus.Failed,
        DownloadStatus.Canceled => AgentStatus.Canceled,
        _ => AgentStatus.Downloading
    };

    private static string SiteOf(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) ? uri.IdnHost : string.Empty;

    /// <summary>PDM's own reason, unless it names a link or a folder.</summary>
    internal static string SafeReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) || reason.Contains("://") || reason.Contains(":\\") || reason.Contains("\\\\")
            ? "The download failed. The user can see the reason in PDM."
            : AiAppRules.Clean(reason);

    /// <summary>A request the user is asked about.</summary>
    private sealed class Question(
        ConnectedAiApp app, Guid id, Uri link, string fileName, RemoteFileInfo info, string? folder, string target,
        string? sha256, DateTimeOffset asked)
    {
        private readonly object _gate = new();
        private string _status = AgentStatus.WaitingForUser;
        private string? _message = "Waiting for the user to answer in the PDM window.";

        public ConnectedAiApp App { get; } = app;
        public Guid Id { get; } = id;
        public Uri Link { get; } = link;
        public string FileName { get; } = fileName;
        public RemoteFileInfo Info { get; } = info;

        /// <summary>The folder the app named, or null.</summary>
        public string? Folder { get; } = folder;
        public string? Sha256 { get; } = sha256;
        public DateTimeOffset Asked { get; } = asked;
        public CancellationTokenSource Withdrawn { get; } = new();
        public bool AppKnowsFolder { get; set; }

        /// <summary>For the activity list.</summary>
        public string What => $"{FileName} from {Info.EffectiveUrl.IdnHost} to {target}";

        public string Status
        {
            get { lock (_gate) { return _status; } }
        }

        /// <summary>Settles the question. Only the first call counts.</summary>
        public void End(string status, string? message)
        {
            lock (_gate)
            {
                if (_status == AgentStatus.WaitingForUser)
                {
                    _status = status;
                    _message = message;
                }
            }
        }

        public AgentDownload Describe()
        {
            lock (_gate)
            {
                return new AgentDownload
                {
                    Id = Id.ToString("N"),
                    FileName = FileName,
                    Site = Info.EffectiveUrl.IdnHost,
                    Status = _status,
                    Message = _message,
                    SizeBytes = Info.TotalBytes
                };
            }
        }
    }

    /// <summary>What one app did lately, for the limits.</summary>
    private sealed class Usage
    {
        private const int PerMinute = 240;
        private const int NetworkPerMinute = 30;
        private const int DeclinesBeforeQuiet = 3;

        private readonly object _gate = new();
        private readonly Queue<DateTimeOffset> _all = new();
        private readonly Queue<DateTimeOffset> _network = new();
        private int _declines;
        private DateTimeOffset _quietUntil;
        private DateTime _day;
        private long _automaticBytes;

        public bool TryAcquire(DateTimeOffset now, bool usesNetwork)
        {
            lock (_gate)
            {
                if (Recent(_all, now) >= PerMinute || (usesNetwork && Recent(_network, now) >= NetworkPerMinute))
                {
                    return false;
                }

                _all.Enqueue(now);
                if (usesNetwork)
                {
                    _network.Enqueue(now);
                }

                return true;
            }
        }

        public bool IsQuiet(DateTimeOffset now)
        {
            lock (_gate)
            {
                return now < _quietUntil;
            }
        }

        public void Answered(DateTimeOffset now, bool accepted, TimeSpan quiet)
        {
            lock (_gate)
            {
                _declines = accepted ? 0 : _declines + 1;
                if (_declines >= DeclinesBeforeQuiet)
                {
                    _declines = 0;
                    _quietUntil = now + quiet;
                }
            }
        }

        public bool TryUseAutomatic(DateTimeOffset now, long bytes)
        {
            lock (_gate)
            {
                if (_day != now.UtcDateTime.Date)
                {
                    _day = now.UtcDateTime.Date;
                    _automaticBytes = 0;
                }

                if (bytes > AutomaticBytesPerDay - _automaticBytes)
                {
                    return false;
                }

                _automaticBytes += bytes;
                return true;
            }
        }

        private static int Recent(Queue<DateTimeOffset> times, DateTimeOffset now)
        {
            while (times.TryPeek(out DateTimeOffset first) && now - first > TimeSpan.FromMinutes(1))
            {
                times.Dequeue();
            }

            return times.Count;
        }
    }
}
