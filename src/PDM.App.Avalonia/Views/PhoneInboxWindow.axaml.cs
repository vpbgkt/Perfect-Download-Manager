using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Views;

/// <summary>
/// Appears when links arrive from a phone, so the user can choose which to open. Closes when every new link
/// has been opened or removed. Closing it earlier keeps the rest in the list of recent links.
/// </summary>
public partial class PhoneInboxWindow : Window
{
    private readonly PhoneLinkService? _service;

    // What the user has had in front of them. A link that arrives while the window closes is not among them.
    private readonly HashSet<string> _shown = [];

    public PhoneInboxWindow()
    {
        InitializeComponent();
    }

    /// <param name="service">Holds the links.</param>
    /// <param name="open">Opens one link in the browser or in PDM.</param>
    public PhoneInboxWindow(PhoneLinkService service, Func<PhoneLink, Task> open) : this()
    {
        _service = service;
        _service.Changed += OnServiceChanged;
        Links.Follow(service, open);
        UpdateHeading();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_service is not null)
        {
            _service.Changed -= OnServiceChanged;
            _ = _service.MarkSeenAsync(_shown);
        }
    }

    private void OnServiceChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (UpdateHeading() == 0)
        {
            Close();
        }
    });

    /// <returns>How many links are new.</returns>
    private int UpdateHeading()
    {
        PhoneLink[] added = _service!.Links.Where(l => l.IsNew).ToArray();
        _shown.UnionWith(added.Select(l => l.Id));
        HeadingText.Text = added.Length == 1 ? "New link from your phone" : $"{added.Length} new links from your phone";
        return added.Length;
    }

    private void OnRemoveAll(object? sender, RoutedEventArgs e) => _ = _service!.ClearLinksAsync();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
