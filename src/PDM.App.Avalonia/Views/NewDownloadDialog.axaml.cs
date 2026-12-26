using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PDM.App.Avalonia.Views;

/// <summary>The user's choice on the browser-capture "New download detected" prompt.</summary>
public enum NewDownloadChoice
{
    Cancel,
    StartNow,
    SaveForLater,

    /// <summary>Offered for links from a phone, which can turn out to belong in the browser.</summary>
    OpenInBrowser
}

/// <summary>
/// Confirmation prompt shown when the browser extension captures a new download, or a paired phone
/// sends one. Offers three choices so the user is never surprised by an unwanted download starting silently. Shown as its
/// own window (not owned by the main window) so it never brings the dashboard with it; the chosen
/// <see cref="NewDownloadChoice"/> is read from <see cref="Choice"/> once it closes.
/// </summary>
public partial class NewDownloadDialog : Window
{
    public NewDownloadDialog()
    {
        InitializeComponent();
    }

    /// <param name="url">The captured link.</param>
    /// <param name="suggestedFileName">The browser's file name, or null to infer it from the link.</param>
    /// <param name="defaultFolder">Where the download goes unless the user picks another folder.</param>
    /// <param name="phoneName">The phone that sent the link, or null when it came from the browser.</param>
    public NewDownloadDialog(Uri url, string? suggestedFileName, string defaultFolder, string? phoneName = null) : this()
    {
        if (phoneName is not null)
        {
            Title = "Download from your phone";
            IntroText.Text = $"{phoneName} sent you a file. What would you like to do?";
            BrowserButton.IsVisible = true;
        }

        SaveLocation.SetDefaultFolder(defaultFolder);
        UrlText.Text = url.ToString();
        FileNameText.Text = string.IsNullOrWhiteSpace(suggestedFileName)
            ? InferFileNameFromUrl(url)
            : suggestedFileName!;
    }

    /// <summary>The resolved file name shown in the prompt (used by the caller for messaging).</summary>
    public string FileName => FileNameText.Text ?? "(unknown)";

    /// <summary>The folder the user picked for this download, or null when they left the default.</summary>
    public string? ChosenFolder => SaveLocation.ChosenFolder;

    /// <summary>The button the user pressed; <see cref="NewDownloadChoice.Cancel"/> if the window was closed any other way.</summary>
    public NewDownloadChoice Choice { get; private set; } = NewDownloadChoice.Cancel;

    private void OnStartNow(object? sender, RoutedEventArgs e) => Choose(NewDownloadChoice.StartNow);

    private void OnSaveForLater(object? sender, RoutedEventArgs e) => Choose(NewDownloadChoice.SaveForLater);

    private void OnOpenInBrowser(object? sender, RoutedEventArgs e) => Choose(NewDownloadChoice.OpenInBrowser);

    private void OnCancel(object? sender, RoutedEventArgs e) => Choose(NewDownloadChoice.Cancel);

    private void Choose(NewDownloadChoice choice)
    {
        Choice = choice;
        Close(choice);
    }

    private static string InferFileNameFromUrl(Uri url)
    {
        try
        {
            string last = url.AbsolutePath.TrimEnd('/').Split('/')[^1];
            last = Uri.UnescapeDataString(last);
            return string.IsNullOrWhiteSpace(last) ? "(unknown)" : last;
        }
        catch (Exception)
        {
            return "(unknown)";
        }
    }
}
