using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace PDM.App.Avalonia.Views;

/// <summary>
/// "Add a download" dialog: the URL and where to save it. Returns the entered URL (trimmed) via
/// <see cref="Window.ShowDialog{T}"/>, or null when cancelled; read <see cref="ChosenFolder"/> after it.
/// </summary>
public partial class AddDownloadDialog : Window
{
    /// <param name="downloadsRoot">The main download folder, which files are sorted into by type.</param>
    public AddDownloadDialog(string downloadsRoot) : this()
    {
        SaveLocation.SetSortedDefault(downloadsRoot);
    }

    public AddDownloadDialog()
    {
        InitializeComponent();
        // Prefill with a clipboard URL when present, so the common paste-then-add path is one click.
        Opened += OnOpened;
    }

    /// <summary>
    /// Creates an Add Download dialog with a pre-filled URL.
    /// Useful for "Download Again" flow where the URL is already known.
    /// Skips clipboard detection when a URL is provided.
    /// </summary>
    public AddDownloadDialog(string downloadsRoot, string initialUrl) : this(downloadsRoot)
    {
        // Set URL before the window opens to avoid clipboard override
        UrlBox.Text = initialUrl;
        // Don't check clipboard when URL is pre-filled
        Opened -= OnOpened;
        Opened += (_, _) =>
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
        };
    }

    /// <summary>The folder the user picked for this download, or null when they left the default.</summary>
    public string? ChosenFolder => SaveLocation.ChosenFolder;

    private async void OnOpened(object? sender, EventArgs e)
    {
        IClipboard? clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && string.IsNullOrEmpty(UrlBox.Text))
        {
            string? text = await clipboard.GetTextAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(text) &&
                Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                UrlBox.Text = text.Trim();
            }
        }

        UrlBox.Focus();
    }

    private void OnAdd(object? sender, RoutedEventArgs e)
    {
        string? url = UrlBox.Text?.Trim();
        Close(string.IsNullOrWhiteSpace(url) ? null : url);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
