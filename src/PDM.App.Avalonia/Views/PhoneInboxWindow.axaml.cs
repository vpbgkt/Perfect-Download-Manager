using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Views;

/// <summary>One waiting link in the list.</summary>
public sealed record PhoneLinkRow(PhoneLink Link)
{
    public string Address => Link.Url.AbsoluteUri;

    public string Detail => $"{Link.PhoneName}, {Link.Sent.ToLocalTime():d MMM, HH:mm}";
}

/// <summary>
/// Links that arrived together, or that wait for the user. Nothing here opens by itself. The window closes
/// when the last link is dealt with; closing it earlier keeps the rest.
/// </summary>
public partial class PhoneInboxWindow : Window
{
    private readonly PhoneLinkService? _service;
    private readonly Action<PhoneLink> _open = static _ => { };

    public PhoneInboxWindow()
    {
        InitializeComponent();
    }

    /// <param name="service">Holds the waiting links.</param>
    /// <param name="open">Opens one link and, when that worked, takes it out of the inbox.</param>
    public PhoneInboxWindow(PhoneLinkService service, Action<PhoneLink> open) : this()
    {
        _service = service;
        _open = open;
        _service.Changed += OnServiceChanged;
        Show(_service.Inbox);
    }

    /// <summary>Fills the list; also used by the tests.</summary>
    internal void Show(IReadOnlyList<PhoneLink> links)
    {
        LinksList.ItemsSource = links.Select(l => new PhoneLinkRow(l)).ToArray();
        HeadingText.Text = links.Count == 1 ? "1 link from your phone" : $"{links.Count} links from your phone";
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_service is not null)
        {
            _service.Changed -= OnServiceChanged;
        }
    }

    private void OnServiceChanged() => Dispatcher.UIThread.Post(() =>
    {
        IReadOnlyList<PhoneLink> links = _service!.Inbox;
        if (links.Count == 0)
        {
            Close();
            return;
        }

        Show(links);
    });

    private void OnOpen(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PhoneLinkRow row } button)
        {
            button.IsEnabled = false; // the check before opening can take a moment
            _open(row.Link);
        }
    }

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is PhoneLinkRow row)
        {
            _ = _service?.RemoveLinkAsync(row.Link.Id);
        }
    }

    private async void OnRemoveAll(object? sender, RoutedEventArgs e)
    {
        foreach (PhoneLink link in _service?.Inbox ?? [])
        {
            await _service!.RemoveLinkAsync(link.Id).ConfigureAwait(true);
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
