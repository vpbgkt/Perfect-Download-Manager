using System.Net;
using PDM.Core.Abstractions;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Util;

namespace PDM.Core.Downloading;

/// <summary>
/// High-level entry point for creating and executing downloads. It probes a URL,
/// resolves a collision-free output path, plans segmentation, and runs the transfer
/// via a <see cref="DownloadWorker"/>. Pause, resume, and cancel are expressed through
/// the caller's <see cref="CancellationToken"/>: cancel the token to stop, then either
/// call <see cref="RunAsync"/> again to resume from persisted state, or delete the
/// state to abandon it. Higher-level queueing lives in the download manager layer.
///
/// <para>Downloads that need the browser's sign-in take a <see cref="BrowserSession"/>: the probe uses
/// it as described on <see cref="RemoteFileInspector"/>, and a run whose state says it needs the
/// session gets its own client with the session's cookie jar (see <see cref="IHttpSessionFactory"/>).
/// Every other download uses the shared client exactly as before.</para>
/// </summary>
public sealed class DownloadEngine
{
    private readonly IRemoteFileInspector _inspector;
    private readonly IDownloadStateStore _stateStore;
    private readonly HttpClient _client;
    private readonly DownloadOptions _defaultOptions;
    private readonly IHttpSessionFactory? _sessions;
    private readonly HttpClient? _publicOnlyClient;
    private readonly RemoteFileInspector? _publicOnlyInspector;

    /// <param name="inspector">Probes URLs.</param>
    /// <param name="stateStore">Persists resumable state.</param>
    /// <param name="client">The shared client for downloads without a browser session.</param>
    /// <param name="defaultOptions">Options used when a call does not pass its own.</param>
    /// <param name="sessions">
    /// Creates per-download clients for sign-in downloads. Null runs every download on the shared
    /// client (sessions are then ignored), which is what the CLI and most tests want.
    /// </param>
    /// <param name="publicOnlyClient">
    /// The client for downloads an AI app asked for (see <see cref="PublicOnlyHandler"/>). Without it such
    /// downloads are refused.
    /// </param>
    public DownloadEngine(
        IRemoteFileInspector inspector,
        IDownloadStateStore stateStore,
        HttpClient client,
        DownloadOptions? defaultOptions = null,
        IHttpSessionFactory? sessions = null,
        HttpClient? publicOnlyClient = null)
    {
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _defaultOptions = defaultOptions ?? new DownloadOptions();
        _defaultOptions.Validate();
        _sessions = sessions;
        _publicOnlyClient = publicOnlyClient;
        _publicOnlyInspector = publicOnlyClient is null ? null : new RemoteFileInspector(publicOnlyClient);
    }

    private const string NoPublicOnlyClient = "This engine was not set up for downloads from AI apps.";

    /// <summary>
    /// Probes a link an AI app supplied. Throws <see cref="LinkNotAllowedException"/> when it leads to this
    /// PC or its network.
    /// </summary>
    public Task<RemoteFileInfo> InspectForAppAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return (_publicOnlyInspector ?? throw new InvalidOperationException(NoPublicOnlyClient))
            .InspectAsync(url, referrer: null, cancellationToken);
    }

    /// <summary>
    /// Probes <paramref name="url"/>, plans the download, and persists an initial
    /// <see cref="DownloadState"/> ready to be run. Does not transfer any file data.
    /// </summary>
    /// <param name="url">The resource to download.</param>
    /// <param name="destinationDirectory">Directory the final file will be written to.</param>
    /// <param name="fileNameOverride">Optional explicit file name; server-suggested name is used otherwise.</param>
    /// <param name="category">Category classification (auto-detected from the file name when null).</param>
    /// <param name="overwritePolicy">How to handle a destination path that already exists.</param>
    /// <param name="allowWebPage">
    /// When false (the default), the engine throws <see cref="LikelyWebPageException"/> if the URL
    /// resolves to an HTML page. Set to true to intentionally download the page's HTML source.
    /// </param>
    /// <param name="options">Optional per-download options; engine defaults are used otherwise.</param>
    /// <param name="referrer">
    /// Optional originating page sent as the <c>Referer</c> header on the inspection probe and
    /// persisted on the state so every segment request carries it too. Lets hot-link-protected
    /// downloads that the browser could fetch succeed here as well. Ignored when null/empty.
    /// </param>
    /// <param name="session">
    /// The browser's sign-in for this download, or null. Used for the probe; when the probe needed it,
    /// the state is marked <see cref="DownloadState.UsesBrowserSession"/> and the caller must keep the
    /// session (encrypted) to pass to <see cref="RunAsync"/>.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel probing.</param>
    public async Task<DownloadState> PrepareAsync(
        Uri url,
        string destinationDirectory,
        string? fileNameOverride = null,
        DownloadCategory? category = null,
        OverwritePolicy overwritePolicy = OverwritePolicy.Rename,
        bool allowWebPage = false,
        DownloadOptions? options = null,
        string? referrer = null,
        BrowserSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        RemoteFileInfo info = await _inspector.InspectAsync(url, referrer, session, cancellationToken).ConfigureAwait(false);
        return await PrepareFromInfoAsync(
                url, info, destinationDirectory, fileNameOverride, category, overwritePolicy,
                allowWebPage, options, referrer, session, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Same as <see cref="PrepareAsync"/> but uses an already-obtained <paramref name="info"/> instead
    /// of probing the URL again. This lets a caller that probed for duplicate detection reuse that
    /// single probe for the actual prepare, so a new download never costs two network round trips.
    /// Pass the same <paramref name="session"/> the probe was made with.
    /// </summary>
    public async Task<DownloadState> PrepareFromInfoAsync(
        Uri url,
        RemoteFileInfo info,
        string destinationDirectory,
        string? fileNameOverride = null,
        DownloadCategory? category = null,
        OverwritePolicy overwritePolicy = OverwritePolicy.Rename,
        bool allowWebPage = false,
        DownloadOptions? options = null,
        string? referrer = null,
        BrowserSession? session = null,
        Guid? id = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        DownloadOptions effective = options ?? _defaultOptions;
        effective.Validate();

        // Refuse HTML pages by default so the user gets a clear "not a downloadable file" message
        // instead of silently downloading an unhelpful .html of the landing page.
        if (!allowWebPage && info.IsLikelyWebPage)
        {
            throw new LikelyWebPageException(url, info.ContentType);
        }

        string fileName = FileNameResolver.Sanitize(
            string.IsNullOrWhiteSpace(fileNameOverride) ? info.SuggestedFileName : fileNameOverride);

        Directory.CreateDirectory(destinationDirectory);

        // Fail fast if the destination volume cannot hold the file. This matters especially now that
        // the part file is sparse: SetLength to the full size succeeds even without the space, so a
        // too-small disk would otherwise surface as an opaque IOException partway through a large
        // download instead of a clear, upfront message. Best-effort — skipped when the size is unknown
        // or the free space cannot be queried (e.g. some network paths).
        EnsureSufficientDiskSpace(destinationDirectory, info.TotalBytes);

        string candidate = Path.Combine(destinationDirectory, fileName);
        string destination = ResolveDestination(candidate, overwritePolicy);

        // Reserve the destination by creating an empty part file. This prevents two
        // downloads prepared in quick succession from claiming the same output path,
        // because EnsureUnique already accounts for the ".pdmdownload" sidecar.
        string partPath = destination + DownloadWorker.PartSuffix;
        // Overwrite/Skip may have chosen an existing path; use Create so a stale part
        // file from a previous failed attempt is truncated cleanly.
        using (var reserve = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            // Zero-byte reservation; the worker will size it correctly on first write.
        }

        var segments = SegmentPlanner.Plan(info.TotalBytes, info.SupportsRanges, effective);
        bool usesSession = AdoptSession(session, info);

        var state = new DownloadState
        {
            Id = id ?? Guid.NewGuid(),
            // Persist URLs via AbsoluteUri, NOT ToString(). Uri.ToString() is a display form that
            // unescapes percent-encoded reserved characters (e.g. "%3A" -> ":"), which silently
            // corrupts signed download tokens such as Google Drive's "&at=...%3A..." parameter when
            // the URL is later rebuilt and re-sent. AbsoluteUri preserves the exact escaping so the
            // request we send matches what the browser sent.
            SourceUrl = url.AbsoluteUri,
            EffectiveUrl = info.EffectiveUrl.AbsoluteUri,
            Referrer = string.IsNullOrWhiteSpace(referrer) ? null : referrer,
            UsesBrowserSession = usesSession,
            DestinationPath = destination,
            TotalBytes = info.TotalBytes,
            SupportsRanges = info.SupportsRanges,
            // Remember that HTML was explicitly permitted so the worker won't later treat an HTML
            // body as an expired-link/interstitial error.
            AllowWebPage = allowWebPage,
            ETag = info.ETag,
            LastModified = info.LastModified,
            // Carried through so the finished file can be verified against the server's digest when one
            // was advertised. Null (no digest offered) is normal and simply skips that check.
            ExpectedDigestAlgorithm = info.DigestAlgorithm,
            ExpectedDigestValue = info.DigestValue,
            Status = DownloadStatus.Queued,
            Category = category ?? CategoryClassifier.Classify(fileName),
            Segments = segments
        };

        await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Probes <paramref name="url"/> and returns its <see cref="RemoteFileInfo"/> without
    /// creating or persisting any download state. Used by the "change/refresh URL" flow to
    /// validate that a replacement link points at the same file before it is applied.
    /// </summary>
    public Task<RemoteFileInfo> InspectAsync(
        Uri url, string? referrer = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _inspector.InspectAsync(url, referrer, cancellationToken);
    }

    /// <summary>
    /// Probes <paramref name="url"/> with the browser's sign-in available (see
    /// <see cref="RemoteFileInspector"/>). The result's <see cref="RemoteFileInfo.SessionUse"/> says
    /// whether the session was needed.
    /// </summary>
    public Task<RemoteFileInfo> InspectAsync(
        Uri url, string? referrer, BrowserSession? session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _inspector.InspectAsync(url, referrer, session, cancellationToken);
    }

    /// <summary>
    /// Records on <paramref name="session"/> how the probe in <paramref name="info"/> used it, and
    /// returns whether the download needs it. A download only needs the session when the probe did.
    /// </summary>
    public static bool AdoptSession(BrowserSession? session, RemoteFileInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (session is not { HasCookies: true } || info.SessionUse == BrowserSessionUse.None)
        {
            return false;
        }

        session.SendUserAgent = info.SessionUse == BrowserSessionUse.CookiesAndUserAgent;
        return true;
    }

    /// <summary>
    /// Runs (or resumes) the download described by <paramref name="state"/>. Progress is
    /// reported through <paramref name="progress"/>. Cancelling <paramref name="cancellationToken"/>
    /// pauses the transfer and preserves resumable state.
    /// </summary>
    /// <param name="state">The download to run.</param>
    /// <param name="progress">Receives progress snapshots.</param>
    /// <param name="options">Per-download options; engine defaults otherwise.</param>
    /// <param name="globalLimiter">Shared speed cap across downloads.</param>
    /// <param name="session">
    /// The browser's sign-in, for a state marked <see cref="DownloadState.UsesBrowserSession"/>. The
    /// transfer then runs on its own client with the session's cookie jar, and when it ends the session
    /// takes on any cookies the server refreshed, so the caller can store them for the next resume.
    /// Ignored for other downloads.
    /// </param>
    /// <param name="cancellationToken">Cancel to pause.</param>
    public Task RunAsync(
        DownloadState state,
        IProgress<DownloadProgress>? progress = null,
        DownloadOptions? options = null,
        SpeedLimiter? globalLimiter = null,
        BrowserSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        DownloadOptions effective = options ?? _defaultOptions;
        if (!state.UsesBrowserSession || session is not { HasCookies: true } || _sessions is null)
        {
            HttpClient client = state.RequestedByApp is null
                ? _client
                : _publicOnlyClient ?? throw new InvalidOperationException(NoPublicOnlyClient);
            var worker = new DownloadWorker(state, effective, client, _stateStore, progress, globalLimiter);
            return worker.RunAsync(cancellationToken);
        }

        return RunWithSessionAsync(state, effective, progress, globalLimiter, session, _sessions, cancellationToken);
    }

    private async Task RunWithSessionAsync(
        DownloadState state,
        DownloadOptions options,
        IProgress<DownloadProgress>? progress,
        SpeedLimiter? globalLimiter,
        BrowserSession session,
        IHttpSessionFactory sessions,
        CancellationToken cancellationToken)
    {
        CookieContainer jar = SessionCookies.CreateContainer(session.Cookies);
        using HttpClient client = sessions.CreateClient(jar, session.SendUserAgent ? session.UserAgent : null);
        try
        {
            var worker = new DownloadWorker(state, options, client, _stateStore, progress, globalLimiter);
            await worker.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Servers rotate sign-in cookies during long transfers; keep the fresh ones for the next resume.
            session.Cookies = SessionCookies.Snapshot(jar);
        }
    }

    /// <summary>
    /// Convenience method that prepares and immediately runs a download of <paramref name="url"/>.
    /// </summary>
    public async Task<DownloadState> DownloadAsync(
        Uri url,
        string destinationDirectory,
        string? fileNameOverride = null,
        IProgress<DownloadProgress>? progress = null,
        DownloadCategory? category = null,
        OverwritePolicy overwritePolicy = OverwritePolicy.Rename,
        bool allowWebPage = false,
        DownloadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DownloadState state = await PrepareAsync(
                url, destinationDirectory, fileNameOverride, category, overwritePolicy,
                allowWebPage, options, referrer: null, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await RunAsync(state, progress, options, globalLimiter: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Throws a clear <see cref="DownloadException"/> when the destination volume does not have room for
    /// a file of <paramref name="totalBytes"/>. A small headroom margin is required on top of the file
    /// size so the download does not fill the disk to the last byte. No-op when the size is unknown or
    /// the volume's free space cannot be determined.
    /// </summary>
    private static void EnsureSufficientDiskSpace(string destinationDirectory, long? totalBytes)
    {
        if (totalBytes is not > 0)
        {
            return;
        }

        long required = totalBytes.Value;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(destinationDirectory));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            // Keep a small margin free (64 MiB or 1% of the file, whichever is larger).
            long margin = Math.Max(64L * 1024 * 1024, required / 100);
            if (drive.AvailableFreeSpace < required + margin)
            {
                throw new DownloadException(
                    $"Not enough free space on {root} to download this file. " +
                    $"Need about {FormatSize(required)}, but only {FormatSize(drive.AvailableFreeSpace)} is available.");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Could not determine free space (unusual path, network share, permissions): skip the
            // check rather than block a download that might well succeed.
        }
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    private static string ResolveDestination(string candidate, OverwritePolicy policy)
    {
        return policy switch
        {
            OverwritePolicy.Rename => PathHelper.EnsureUnique(candidate),
            OverwritePolicy.Overwrite => candidate,
            OverwritePolicy.Skip when File.Exists(candidate) =>
                throw new IOException($"A file already exists at '{candidate}' and overwrite policy is Skip."),
            OverwritePolicy.Skip => candidate,
            _ => PathHelper.EnsureUnique(candidate)
        };
    }
}
