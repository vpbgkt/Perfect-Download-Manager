using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PDM.App.Avalonia.Views;
using PDM.App.Services;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Infrastructure;
using PDM.Platform.Windows;

namespace PDM.App.Avalonia.Services;

/// <summary>
/// Owns the browser-capture pipeline for the Avalonia head: pre-authorises the published extension,
/// listens on the per-user named pipe (<see cref="DownloadRequestListener"/>), and turns each captured
/// request into a refresh-relink, a duplicate prompt, a "new download detected" prompt, or an
/// auto-add — mirroring the WPF head's behaviour. All manager/network work stays off the UI thread;
/// only dialogs are marshalled onto it.
/// <para>
/// Every prompt is its own window raised in front of the user (<see cref="AttentionPin"/>), never a
/// dialog owned by the main window: the user is in the browser when a capture arrives, and an owned
/// dialog brought the whole dashboard up with it, or could not open at all when the dashboard was
/// minimized or not shown.
/// </para>
/// <para>
/// A capture may carry the browser's sign-in for the link (its cookies and User-Agent; see
/// <see cref="BrowserSession"/>). The same session object travels from the pre-accept probe through
/// the prompt to the add, so cookies the server set during the probe are kept.
/// </para>
/// </summary>
public sealed class BrowserCaptureService : IAsyncDisposable
{
    private readonly AppHost _host;
    private readonly AvaloniaNotifier _notifier;
    private readonly Action<Guid> _revealDownload;
    private readonly ILogger _logger;
    private DownloadRequestListener? _listener;

    // Hard gate so a burst can never stack "New download detected" dialogs (mirrors the WPF head).
    private int _promptShowing;

    // The open "New download detected" prompt, so a repeat capture can bring it back to the front.
    // Only touched on the UI thread.
    private AttentionPin? _openPrompt;

    // Inspection done by ReturnToBrowserAsync before the browser is answered, handed to HandleAsync
    // (keyed by request URL) so an accepted download is still probed only once. The session the probe
    // used goes with it, since the probe may have added cookies the server set.
    private readonly ConcurrentDictionary<string, (DuplicateInfo? Duplicate, RemoteFileInfo? Info, BrowserSession? Session)>
        _inspected = new(StringComparer.Ordinal);

    /// <param name="host">The composition root.</param>
    /// <param name="notifier">In-app toasts for low-stakes confirmations.</param>
    /// <param name="revealDownload">
    /// Shows an existing download (its popup) for the duplicate prompt's "Show existing" choice. Called
    /// on the UI thread.
    /// </param>
    public BrowserCaptureService(AppHost host, AvaloniaNotifier notifier, Action<Guid> revealDownload)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _revealDownload = revealDownload ?? throw new ArgumentNullException(nameof(revealDownload));
        _logger = host.LoggerFactory.CreateLogger("PDM.BrowserIntegration");
    }

    /// <summary>Pre-authorises the store extension (off-thread) and starts the capture listener.</summary>
    public void Start()
    {
        _ = Task.Run(() =>
        {
            string hostExe = Path.Combine(AppContext.BaseDirectory, "pdm-native-host.exe");
            NativeHostRegistrar.EnsureStoreExtensionRegistered(hostExe);
        });

        _listener = new DownloadRequestListener(HandleAsync, _logger, ReturnToBrowserAsync);
        _listener.Start();
    }

    /// <summary>
    /// Runs before the browser is answered. True when PDM's own request gets an HTML page where the
    /// browser got a file: typically a document behind a login, a session cookie or a JavaScript
    /// check (PubMed Central's "Preparing to download ..." page), which only the browser can pass.
    /// The browser then downloads it itself instead of PDM failing with "this is a web page".
    /// When the capture carries the browser's sign-in, the probe uses it first, so a file that only a
    /// signed-in user can fetch is taken over rather than sent back.
    /// </summary>
    private async Task<bool> ReturnToBrowserAsync(DownloadRequest request, CancellationToken cancellationToken)
    {
        // A refresh capture is correlated by HandleAsync, which probes for itself.
        if (!TryGetHttpUri(request.Url, out Uri? uri) || _host.RefreshCoordinator.Current is not null)
        {
            return false;
        }

        BrowserSession? session = request.ToBrowserSession();
        var (duplicate, info) = await _host.DownloadManager
            .InspectForDuplicateAsync(uri, request.Referrer, request.FileName, session, cancellationToken)
            .ConfigureAwait(false);

        if (info is { IsLikelyWebPage: true })
        {
            return true;
        }

        _inspected[request.Url] = (duplicate, info, session);
        return false;
    }

    private static bool TryGetHttpUri(string url, [NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(url, UriKind.Absolute, out uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task HandleAsync(DownloadRequest request)
    {
        bool preInspected = _inspected.TryRemove(request.Url, out var inspected);
        if (!TryGetHttpUri(request.Url, out Uri? uri))
        {
            return;
        }

        BrowserSession? session = preInspected ? inspected.Session : request.ToBrowserSession();

        // The extension just handed us a real download, so it is installed and talking to PDM.
        // Record that once (even if the user later declines this one) to retire the "add the
        // browser extension" reminder for good.
        _host.MarkBrowserExtensionConnected();

        // Correlate with an armed "refresh from browser" first; a confident match re-links the
        // existing download instead of creating a duplicate.
        if (await TryHandleRefreshCaptureAsync(uri, request.Referrer, session).ConfigureAwait(false))
        {
            return;
        }

        // Resolve identity once (probing when needed) so a dynamic link is still recognised, and the
        // probe is reused for the add so a new download never probes twice.
        var (duplicate, probed) = preInspected
            ? (inspected.Duplicate, inspected.Info)
            : await _host.DownloadManager
                .InspectForDuplicateAsync(uri, request.Referrer, request.FileName, session).ConfigureAwait(false);

        if (duplicate is not null)
        {
            await ShowDuplicatePromptAsync(duplicate, uri, request.Referrer, probed, session).ConfigureAwait(false);
            return;
        }

        if (_host.Settings.ConfirmBrowserDownloads)
        {
            await ShowNewDownloadPromptAsync(uri, request.FileName, request.Directory, request.Referrer,
                probed, session, onRejected: () => _listener?.ForgetRecent(request.Url)).ConfigureAwait(false);
        }
        else
        {
            try
            {
                await _host.DownloadManager.AddAsync(
                    uri, request.Directory, request.FileName,
                    referrer: request.Referrer, startImmediately: true, probedInfo: probed,
                    session: session).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-add of browser download {Url} failed", uri);
                ReportFailure("Download could not start", DescribeAddFailure(ex));
            }
        }
    }

    private async Task<bool> TryHandleRefreshCaptureAsync(Uri uri, string? referrer, BrowserSession? session)
    {
        RefreshCoordinator.ArmedRefresh? armed = _host.RefreshCoordinator.Current;
        if (armed is null)
        {
            return false;
        }

        RefreshCaptureResult result;
        try
        {
            result = await _host.DownloadManager
                .TryRefreshFromCaptureAsync(armed.DownloadId, uri, referrer, session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Refresh correlation failed for {Url}", uri);
            return false;
        }

        switch (result.Match)
        {
            case RefreshMatch.Applied:
                _host.RefreshCoordinator.Disarm(armed.DownloadId);
                _notifier.ShowSuccess("Download link refreshed", $"{armed.FileName} is downloading again.");
                return true;

            case RefreshMatch.RestartRequired:
                _host.RefreshCoordinator.Disarm(armed.DownloadId);
                await PromptRefreshRestartAsync(armed, uri, referrer, result.Change?.Message, session)
                    .ConfigureAwait(false);
                return true;

            case RefreshMatch.NoDownload:
                _host.RefreshCoordinator.Disarm();
                return false;

            default:
                // Not the file the user was refreshing — leave the arm in place and handle as new.
                return false;
        }
    }

    private async Task ShowDuplicatePromptAsync(
        DuplicateInfo duplicate, Uri uri, string? referrer, RemoteFileInfo? probedInfo, BrowserSession? session)
    {
        // "Show existing" opens that download's popup rather than the dashboard. The shared handler
        // may call reveal from a pool thread, so it is marshalled back to the UI thread.
        await ShowOnUiAsync(() => DuplicatePrompt.HandleAsync(
            new AvaloniaDuplicatePromptView(owner: null), _host.DownloadManager, duplicate, uri, referrer,
            probedInfo, reveal: id => Dispatcher.UIThread.Post(() => _revealDownload(id)), session)).ConfigureAwait(false);
    }

    private async Task PromptRefreshRestartAsync(
        RefreshCoordinator.ArmedRefresh armed, Uri uri, string? referrer, string? reason, BrowserSession? session)
    {
        bool restart = await ShowOnUiAsync(() =>
        {
            var dialog = new ConfirmDialog("Refresh download link",
                $"PDM found a fresh link for \"{armed.FileName}\", but it can't continue your existing progress:\n\n" +
                $"{reason}\n\nDownload it again from the beginning?");
            return new AttentionPin(dialog).ShowUnownedAsync(() => dialog.Confirmed);
        }).ConfigureAwait(false);

        if (!restart)
        {
            return;
        }

        try
        {
            await _host.DownloadManager.ChangeUrlAsync(armed.DownloadId, uri, referrer, ReplaceUrlMode.Restart, session)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportFailure("Could not restart download", ex.Message);
        }
    }

    private async Task ShowNewDownloadPromptAsync(
        Uri uri, string? suggestedFileName, string? directory, string? referrer,
        RemoteFileInfo? probedInfo, BrowserSession? session, Action? onRejected)
    {
        // Cheap CAS: only one prompt visible at a time; excess requests in a burst are dropped.
        if (Interlocked.CompareExchange(ref _promptShowing, 1, 0) != 0)
        {
            // Often this is the user clicking the link again because they never saw the open prompt.
            // Bring it back to the front instead of dropping the retry with no feedback at all.
            _logger.LogInformation("A download prompt is already open; raising it instead of prompting for {Url}", uri);
            Dispatcher.UIThread.Post(() => _openPrompt?.Raise());
            return;
        }

        try
        {
            // The results are read on the UI thread while the window closes: the code below runs on a
            // pool thread, where reading the dialog's controls throws.
            (NewDownloadChoice choice, string fileName) = await ShowOnUiAsync(() =>
            {
                var dialog = new NewDownloadDialog(uri, suggestedFileName);
                var pin = new AttentionPin(dialog);
                _openPrompt = pin;
                dialog.Closed += (_, _) => _openPrompt = null;
                return pin.ShowUnownedAsync(() => (dialog.Choice, dialog.FileName));
            }).ConfigureAwait(false);

            switch (choice)
            {
                case NewDownloadChoice.StartNow:
                    try
                    {
                        await _host.DownloadManager.AddAsync(uri, directory, suggestedFileName,
                            referrer: referrer, startImmediately: true, probedInfo: probedInfo,
                            session: session).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Start-now of browser download {Url} failed", uri);
                        ReportFailure("Download could not start", DescribeAddFailure(ex));
                    }
                    break;

                case NewDownloadChoice.SaveForLater:
                    try
                    {
                        await _host.DownloadManager.AddAsync(uri, directory, suggestedFileName,
                            saveForLater: true, referrer: referrer, probedInfo: probedInfo,
                            session: session).ConfigureAwait(false);
                        _notifier.ShowInfo("Saved for later",
                            $"{fileName} is in your queue, paused. Right-click Resume when you're ready.");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Save-for-later of browser download {Url} failed", uri);
                        ReportFailure("Download could not be saved", DescribeAddFailure(ex));
                    }
                    break;

                default:
                    onRejected?.Invoke();
                    break;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _promptShowing, 0);
        }
    }

    /// <summary>
    /// Tells the user a captured download did not go through, in a window raised in front of them.
    /// Not a toast: toasts live in the main window, which is behind the browser (or not open at all)
    /// when a capture fails, so the failure used to look like the link was never caught.
    /// </summary>
    private static void ReportFailure(string title, string message) =>
        Dispatcher.UIThread.Post(() =>
        {
            var dialog = new MessageDialog(title, message);
            _ = new AttentionPin(dialog).ShowUnownedAsync();
        });

    private static string DescribeAddFailure(Exception ex) => ex switch
    {
        LikelyWebPageException => "That link points to a web page, not a downloadable file.",
        HttpRequestException http when http.StatusCode is { } status =>
            $"The server refused the download ({(int)status} {status}). It may require signing in on the page first.",
        HttpRequestException => "Could not reach the server for that download. Check your connection and try again.",
        TaskCanceledException or TimeoutException => "The server took too long to respond. Please try again.",
        _ => string.IsNullOrWhiteSpace(ex.Message) ? "The download could not be started." : ex.Message
    };

    /// <summary>Runs an async UI operation on the Avalonia UI thread and returns its result.</summary>
    private static async Task<T> ShowOnUiAsync<T>(Func<Task<T>> show)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return await show().ConfigureAwait(false);
        }

        // Avalonia's InvokeAsync(Func<Task<T>>) unwraps the inner task, so a single await yields T.
        return await Dispatcher.UIThread.InvokeAsync(show);
    }

    /// <summary>Runs an async UI operation (no result) on the Avalonia UI thread.</summary>
    private static async Task ShowOnUiAsync(Func<Task> show)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            await show().ConfigureAwait(false);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(show);
    }

    public async ValueTask DisposeAsync()
    {
        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
            _listener = null;
        }
    }
}
