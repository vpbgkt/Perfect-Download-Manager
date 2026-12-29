using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Views;

/// <summary>One link in the list.</summary>
public sealed record PhoneLinkRow(PhoneLink Link)
{
    public string Address => Link.Url.AbsoluteUri;

    public string Detail =>
        $"{Link.PhoneName}, {Link.Sent.ToLocalTime():d MMM, HH:mm}" +
        (Link.Opened is not null ? ", opened" : Link.IsNew ? string.Empty : ", not opened");

    public string OpenText => Link.Opened is null ? "Open" : "Open again";

    /// <summary>What a screen reader says for the row's buttons.</summary>
    public string OpenLabel => $"{OpenText} {Address}";
    public string RemoveLabel => $"Remove {Address}";
}

/// <summary>
/// The last links from the user's phones: the new ones first, then the earlier ones. Follows the service by
/// itself. Nothing here opens unless the user presses its button.
/// </summary>
public partial class PhoneLinkList : UserControl
{
    private PhoneLinkService? _service;
    private Func<PhoneLink, Task> _open = static _ => Task.CompletedTask;

    public PhoneLinkList()
    {
        InitializeComponent();
    }

    /// <param name="service">Holds the links.</param>
    /// <param name="open">Opens one link in the browser or in PDM.</param>
    public void Follow(PhoneLinkService service, Func<PhoneLink, Task> open)
    {
        _service = service;
        _open = open;
        _service.Changed += OnServiceChanged;
        Refresh();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_service is not null)
        {
            _service.Changed -= OnServiceChanged;
        }
    }

    private void OnServiceChanged() => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        PhoneLinkRow[] rows = _service!.Links.Select(l => new PhoneLinkRow(l)).ToArray();
        PhoneLinkRow[] added = rows.Where(r => r.Link.IsNew).ToArray();
        NewLinks.ItemsSource = added;
        EarlierLinks.ItemsSource = rows.Except(added).ToArray();
        EarlierText.IsVisible = added.Length > 0 && added.Length < rows.Length;
    }

    private async void OnOpen(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PhoneLinkRow row } button)
        {
            return;
        }

        // PDM first asks the site whether this is a page or a file, which can take a moment.
        button.IsEnabled = false;
        button.Content = "Opening...";
        try
        {
            await _open(row.Link).ConfigureAwait(true);
        }
        finally
        {
            button.Content = row.OpenText;
            button.IsEnabled = true;
        }
    }

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is PhoneLinkRow row)
        {
            _ = _service!.RemoveLinkAsync(row.Link.Id);
        }
    }
}
