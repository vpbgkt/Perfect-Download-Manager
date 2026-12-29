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
/// Shows links that arrive from a paired phone, and opens the ones the user picks: a page in the browser, a
/// file in PDM's prompt. Nothing opens by itself.
/// </summary>
public sealed class PhoneLinkHandler : IDisposable
{
    // Past this PDM does not know what the link is, and the browser handles anything.
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(8);

    private readonly AppHost _host;
    private readonly PhoneLinkService _service;
    private readonly DownloadPrompts _prompts;
    private readonly ILogger _logger;

    // The open window and its pin. Only touched on the UI thread.
    private PhoneInboxWindow? _list;
    private AttentionPin? _listPin;

    public PhoneLinkHandler(AppHost host, PhoneLinkService service, DownloadPrompts prompts)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _logger = host.LoggerFactory.CreateLogger("PDM.PhoneLinks");
    }

    /// <summary>Starts receiving, and shows links the user did not get to see last time.</summary>
    public void Start()
    {
        _service.LinksArrived += OnLinksArrived;
        _ = Task.Run(async () =>
        {
            try
            {
                await _service.StartAsync().ConfigureAwait(false);
                if (_service.Links.Any(l => l.IsNew))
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

    private void OnLinksArrived(IReadOnlyList<PhoneLink> links) => ShowList();

    /// <summary>Opens or downloads one link because the user asked for it.</summary>
    public async Task OpenAsync(PhoneLink link)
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
                if (outcome is PromptOutcome.Busy or PromptOutcome.Declined)
                {
                    return; // it stays in the list as it was
                }

                openInBrowser = outcome == PromptOutcome.OpenInBrowser;
            }
            else
            {
                openInBrowser = true;
            }

            if (openInBrowser)
            {
                OpenInBrowser(link.Url);
            }

            await _service.MarkOpenedAsync(link.Id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A link from the phone could not be opened.");
            DownloadPrompts.ReportFailure("Could not open the link from your phone",
                "It is still in the list, so you can try again: Add download, Send links from phone.");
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

    /// <summary>Shows the new links in front of the user, or brings the open window back.</summary>
    private void ShowList() => Dispatcher.UIThread.Post(() =>
    {
        if (_list is not null)
        {
            _listPin?.Raise();
            return;
        }

        if (!_service.Links.Any(l => l.IsNew))
        {
            return; // opened or removed in PDM's own window meanwhile
        }

        var window = new PhoneInboxWindow(_service, link => Task.Run(() => OpenAsync(link)));
        window.Closed += (_, _) => (_list, _listPin) = (null, null);
        (_list, _listPin) = (window, new AttentionPin(window));
        _ = _listPin.ShowUnownedAsync();
    });

    /// <inheritdoc />
    public void Dispose() => _service.LinksArrived -= OnLinksArrived;
}
