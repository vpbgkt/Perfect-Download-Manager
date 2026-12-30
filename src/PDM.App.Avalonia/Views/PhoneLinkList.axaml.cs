using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.App.ViewModels;
using PDM.Core.Models;
using PDM.Core.Util;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Views;

/// <summary>One link in the list.</summary>
public sealed record PhoneLinkRow(PhoneLink Link)
{
    private const string WebPageGlyph = "\uE774";

    // Exactly one of these is true. It decides the group and the color.
    public bool IsOpened => Link.Opened is not null;
    public bool IsNew => Link.IsNew && !IsOpened;
    public bool IsWaiting => !Link.IsNew && !IsOpened;

    public string Address => Link.Url.AbsoluteUri;

    /// <summary>The site on its own, so the user sees at once where a link really leads.</summary>
    public string Site => Link.Url.Authority;

    public string Rest => Link.Url.PathAndQuery + Link.Url.Fragment;

    public bool HasRest => Rest != "/";

    /// <summary>The sidebar's icon for a file the address names, a globe for anything else.</summary>
    public string Glyph => CategoryClassifier.Classify(Link.Url.AbsolutePath) is var category and not DownloadCategory.General
        ? CategoryFilterItem.For(category).Glyph
        : WebPageGlyph;

    public string Detail => $"{Link.PhoneName}, {Link.Sent.ToLocalTime():d MMM, HH:mm}";

    public string OpenText => IsOpened ? "Open again" : "Open";

    /// <summary>What a screen reader says for the row's buttons.</summary>
    public string OpenLabel => $"{OpenText} {Address}";
    public string RemoveLabel => $"Remove {Address}";
}

/// <summary>Links in the same state, newest first. Never empty.</summary>
public sealed record PhoneLinkGroup(string Title, string Glyph, IReadOnlyList<PhoneLinkRow> Rows)
{
    public PhoneLinkRow First => Rows[0];
}

/// <summary>
/// The last links from the user's phones, grouped into new, not opened and opened. Follows the service by
/// itself. Nothing here opens unless the user presses its button.
/// </summary>
public partial class PhoneLinkList : UserControl
{
    private PhoneLinkService? _service;
    private Func<PhoneLink, Task> _open = static _ => Task.CompletedTask;
    private IReadOnlyList<PhoneLink> _shown = [];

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
        // The service also reports connection changes. Those must not rebuild a row the user is about to press.
        IReadOnlyList<PhoneLink> links = _service!.Links;
        if (links.SequenceEqual(_shown))
        {
            return;
        }

        _shown = links;
        PhoneLinkRow[] rows = links.Select(l => new PhoneLinkRow(l)).ToArray();
        Groups.ItemsSource = new PhoneLinkGroup[]
        {
            new("New", "\uE896", rows.Where(r => r.IsNew).ToArray()),
            new("Not opened", "\uE823", rows.Where(r => r.IsWaiting).ToArray()),
            new("Opened", "\uE73E", rows.Where(r => r.IsOpened).ToArray()),
        }.Where(g => g.Rows.Count > 0).ToArray();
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
