using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PDM.App.Avalonia.Views;
using PDM.App.Services;
using PDM.Core.Models;
using PDM.Infrastructure;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Services;

/// <summary>
/// Acts on links that arrive from a paired phone: a page opens in the browser, a file opens PDM's prompt,
/// and several links that waited together go into one list instead of opening many tabs at once.
/// </summary>
public sealed class PhoneLinkHandler : IDisposable
{
    // Past this PDM does not know what the link is, and the browser handles anything.
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(8);

    private readonly AppHost _host;
    private readonly PhoneLinkService _service;
    private readonly DownloadPrompts _prompts;
    private readonly ILogger _logger;

    // The open list and its pin. Only touched on the UI thread.
    private PhoneInboxWindow? _list;
    private AttentionPin? _listPin;

    public PhoneLinkHandler(AppHost host, PhoneLinkService service, DownloadPrompts prompts)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _logger = host.LoggerFactory.CreateLogger("PDM.PhoneLinks");
    }

    /// <summary>Starts receiving, and shows links left over from last time.</summary>
    public void Start()
    {
        _service.LinksArrived += OnLinksArrived;
        _ = Task.Run(async () =>
        {
            try
            {
                await _service.StartAsync().ConfigureAwait(false);
                if (_service.Inbox.Count > 0)
                {
                    ShowList();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Links from the phone could not be started.");
            }
        });
    }

    private void OnLinksArrived(IReadOnlyList<PhoneLink> links)
    {
        if (links.Count == 1 && _service.Inbox.Count == 1)
        {
            _ = Task.Run(() => HandleAsync(links[0], userAsked: false));
        }
        else
        {
            ShowList();
        }
    }

    /// <summary>Opens or downloads one link and takes it out of the inbox.</summary>
    /// <param name="link">The link.</param>
    /// <param name="userAsked">The user pressed Open, so a page is not held back to ask first.</param>
    public async Task HandleAsync(PhoneLink link, bool userAsked)
    {
        try
        {
            (DuplicateInfo? duplicate, RemoteFileInfo? info) = await CheckAsync(link.Url).ConfigureAwait(false);
            bool openInBrowser = false;
            if (duplicate is not null)
            {
                await _prompts.ShowDuplicateAsync(duplicate, link.Url, referrer: null, info, session: null)
                    .ConfigureAwait(false);
            }
            else if (PhoneLinkRules.IsClearlyAFile(info))
            {
                PromptOutcome outcome = await _prompts.ShowNewDownloadAsync(link.Url, suggestedFileName: null,
                    directory: null, referrer: null, info, session: null, link.PhoneName).ConfigureAwait(false);
                if (outcome == PromptOutcome.Busy)
                {
                    ShowList(); // it stays there until the user gets to it
                    return;
                }

                openInBrowser = outcome == PromptOutcome.OpenInBrowser;
            }
            else if (_host.Settings.AskBeforeOpeningPhoneLinks && !userAsked)
            {
                ShowList();
                return;
            }
            else
            {
                openInBrowser = true;
            }

            if (openInBrowser)
            {
                OpenInBrowser(link.Url);
            }

            await _service.RemoveLinkAsync(link.Id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A link from the phone could not be opened.");
            DownloadPrompts.ReportFailure("Could not open the link from your phone",
                "It is still in the list, so you can try again: More, Send links from phone.");
        }
    }

    private async Task<(DuplicateInfo? Duplicate, RemoteFileInfo? Info)> CheckAsync(Uri url)
    {
        using var timeout = new CancellationTokenSource(CheckTimeout);
        try
        {
            return await _host.DownloadManager
                .InspectForDuplicateAsync(url, referrer: null, candidateFileName: null, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
    }

    /// <summary>The service only passes on http and https links, so this can never start a program.</summary>
    private static void OpenInBrowser(Uri url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Windows has no browser set for web links.", ex);
        }
    }

    /// <summary>Shows the waiting links in front of the user, or brings the open list back.</summary>
    public void ShowList() => Dispatcher.UIThread.Post(() =>
    {
        if (_list is not null)
        {
            _list.Show(_service.Inbox); // also makes an Open button that had to wait usable again
            _listPin?.Raise();
            return;
        }

        var window = new PhoneInboxWindow(_service, link => _ = Task.Run(() => HandleAsync(link, userAsked: true)));
        window.Closed += (_, _) => (_list, _listPin) = (null, null);
        (_list, _listPin) = (window, new AttentionPin(window));
        _ = _listPin.ShowUnownedAsync();
    });

    /// <inheritdoc />
    public void Dispose() => _service.LinksArrived -= OnLinksArrived;
}
