using System.Net.Http;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PDM.App.Avalonia.Views;
using PDM.App.Services;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Infrastructure;

namespace PDM.App.Avalonia.Services;

/// <summary>How a "new download" prompt ended.</summary>
public enum PromptOutcome
{
    /// <summary>The user started the download or saved it for later.</summary>
    Accepted,

    /// <summary>The user cancelled or closed the prompt.</summary>
    Declined,

    /// <summary>The user wants the link in the browser instead (links from a phone only).</summary>
    OpenInBrowser,

    /// <summary>Another prompt is open, so this one was not shown. The open one was brought to the front.</summary>
    Busy
}

/// <summary>
/// The questions PDM asks when a download comes from outside its own window: from the browser extension or
/// a paired phone. One instance is shared, so only one "new download" prompt is ever open.
/// </summary>
public sealed class DownloadPrompts
{
    private readonly AppHost _host;
    private readonly AvaloniaNotifier _notifier;
    private readonly Action<Guid> _revealDownload;
    private readonly ILogger _logger;

    // Hard gate so a burst can never stack "New download detected" dialogs.
    private int _promptShowing;

    // The open "New download detected" prompt, so a repeat capture can bring it back to the front.
    // Only touched on the UI thread.
    private AttentionPin? _openPrompt;

    /// <param name="host">The composition root.</param>
    /// <param name="notifier">In-app toasts for low-stakes confirmations.</param>
    /// <param name="revealDownload">
    /// Shows an existing download (its popup) for the duplicate prompt's "Show existing" choice. Called
    /// on the UI thread.
    /// </param>
    public DownloadPrompts(AppHost host, AvaloniaNotifier notifier, Action<Guid> revealDownload)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _revealDownload = revealDownload ?? throw new ArgumentNullException(nameof(revealDownload));
        _logger = host.LoggerFactory.CreateLogger("PDM.Prompts");
    }

    /// <summary>Asks whether to download <paramref name="uri"/>, and starts or saves it.</summary>
    /// <param name="uri">The link.</param>
    /// <param name="suggestedFileName">The sender's file name, or null.</param>
    /// <param name="directory">The sender's folder, or null for the folder of its file type.</param>
    /// <param name="referrer">The page the link was on, or null.</param>
    /// <param name="probedInfo">What is already known about the file, to avoid asking the server twice.</param>
    /// <param name="session">The browser's sign-in, or null.</param>
    /// <param name="phoneName">The phone that sent the link, or null for a browser capture.</param>
    public async Task<PromptOutcome> ShowNewDownloadAsync(
        Uri uri, string? suggestedFileName, string? directory, string? referrer,
        RemoteFileInfo? probedInfo, BrowserSession? session, string? phoneName = null)
    {
        // Cheap CAS: only one prompt visible at a time; excess requests in a burst are dropped.
        if (Interlocked.CompareExchange(ref _promptShowing, 1, 0) != 0)
        {
            // Often this is the user clicking the link again because they never saw the open prompt.
            // Bring it back to the front instead of dropping the retry with no feedback at all.
            _logger.LogInformation("A download prompt is already open; raising it instead of prompting for {Url}", uri);
            Dispatcher.UIThread.Post(() => _openPrompt?.Raise());
            return PromptOutcome.Busy;
        }

        try
        {
            // The results are read on the UI thread while the window closes: the code below runs on a
            // pool thread, where reading the dialog's controls throws.
            string defaultFolder = directory ??
                _host.DownloadManager.ResolveDefaultFolder(uri, suggestedFileName, probedInfo);
            (NewDownloadChoice choice, string fileName, string? chosenFolder) = await ShowOnUiAsync(() =>
            {
                var dialog = new NewDownloadDialog(
                    uri, suggestedFileName ?? probedInfo?.SuggestedFileName, defaultFolder, phoneName);
                var pin = new AttentionPin(dialog);
                _openPrompt = pin;
                dialog.Closed += (_, _) => _openPrompt = null;
                return pin.ShowUnownedAsync(() => (dialog.Choice, dialog.FileName, dialog.ChosenFolder));
            }).ConfigureAwait(false);
            directory = chosenFolder ?? directory;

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
                    return PromptOutcome.Accepted;

                case NewDownloadChoice.OpenInBrowser:
                    return PromptOutcome.OpenInBrowser;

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
                    return PromptOutcome.Accepted;

                default:
                    return PromptOutcome.Declined;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _promptShowing, 0);
        }
    }

    /// <summary>Asks what to do about a file the user already has or is downloading.</summary>
    public async Task ShowDuplicateAsync(
        DuplicateInfo duplicate, Uri uri, string? referrer, RemoteFileInfo? probedInfo, BrowserSession? session)
    {
        // "Show existing" opens that download's popup rather than the dashboard. The shared handler
        // may call reveal from a pool thread, so it is marshalled back to the UI thread.
        await ShowOnUiAsync(() => DuplicatePrompt.HandleAsync(
            new AvaloniaDuplicatePromptView(owner: null), _host.DownloadManager, duplicate, uri, referrer,
            probedInfo, reveal: id => Dispatcher.UIThread.Post(() => _revealDownload(id)), session)).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells the user a download from outside PDM did not go through, in a window raised in front of them.
    /// Not a toast: toasts live in the main window, which is behind the browser (or not open at all)
    /// when a capture fails, so the failure used to look like the link was never caught.
    /// </summary>
    public static void ReportFailure(string title, string message) =>
        Dispatcher.UIThread.Post(() =>
        {
            var dialog = new MessageDialog(title, message);
            _ = new AttentionPin(dialog).ShowUnownedAsync();
        });

    public static string DescribeAddFailure(Exception ex) => ex switch
    {
        LikelyWebPageException => "That link points to a web page, not a downloadable file.",
        HttpRequestException http when http.StatusCode is { } status =>
            $"The server refused the download ({(int)status} {status}). It may require signing in on the page first.",
        HttpRequestException => "Could not reach the server for that download. Check your connection and try again.",
        UnauthorizedAccessException => "Windows does not let PDM save in that folder. Choose another one.",
        TaskCanceledException or TimeoutException => "The server took too long to respond. Please try again.",
        _ => string.IsNullOrWhiteSpace(ex.Message) ? "The download could not be started." : ex.Message
    };

    /// <summary>Runs an async UI operation on the Avalonia UI thread and returns its result.</summary>
    public static async Task<T> ShowOnUiAsync<T>(Func<Task<T>> show)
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
}
