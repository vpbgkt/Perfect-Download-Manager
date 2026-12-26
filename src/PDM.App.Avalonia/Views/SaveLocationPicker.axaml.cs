using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace PDM.App.Avalonia.Views;

/// <summary>
/// The "Save to" row shared by every dialog that adds a download. Shows where the file will go and
/// lets the user pick another folder for this download only; the folders in Settings are not changed.
/// </summary>
public partial class SaveLocationPicker : UserControl
{
    private string? _defaultFolder;
    private string _defaultText = string.Empty;

    public SaveLocationPicker()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The folder the user picked, or null when they left the default. Null is passed on as it is, so
    /// the manager still sorts the file into its category folder once it knows the real file name.
    /// </summary>
    public string? ChosenFolder { get; private set; }

    /// <summary>The words above the folder, "Save to" unless a dialog needs to say what is saved.</summary>
    public string Label
    {
        get => LabelText.Text ?? string.Empty;
        set => LabelText.Text = value;
    }

    /// <summary>Shows the exact folder the download goes to unless the user picks another one.</summary>
    public void SetDefaultFolder(string folder) => SetDefault(folder, folder);

    /// <summary>
    /// For dialogs that open before the file is known: the category folder is decided later, so this
    /// shows the main download folder and says the file is sorted from there.
    /// </summary>
    public void SetSortedDefault(string downloadsRoot) =>
        SetDefault(downloadsRoot, $"{downloadsRoot} (sorted by file type)");

    /// <summary>Uses <paramref name="folder"/> for this download, or shows why PDM cannot save there.</summary>
    /// <returns>True when the folder can be used.</returns>
    public bool TryChoose(string folder)
    {
        if (DescribeProblem(folder) is { } problem)
        {
            ErrorText.Text = problem;
            ErrorText.IsVisible = true;
            return false;
        }

        ChosenFolder = folder;
        Refresh();
        return true;
    }

    private void SetDefault(string folder, string text)
    {
        _defaultFolder = folder;
        _defaultText = text;
        Refresh();
    }

    private void Refresh()
    {
        string text = ChosenFolder ?? _defaultText;
        FolderText.Text = text;
        ToolTip.SetTip(FolderText, text);
        ResetButton.IsVisible = ChosenFolder is not null;
        ErrorText.IsVisible = false;
    }

    private void OnReset(object? sender, RoutedEventArgs e)
    {
        ChosenFolder = null;
        Refresh();
    }

    private async void OnChange(object? sender, RoutedEventArgs e)
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            return;
        }

        IStorageFolder? start = NearestExistingFolder(ChosenFolder ?? _defaultFolder) is { } existing
            ? await storage.TryGetFolderFromPathAsync(existing).ConfigureAwait(true)
            : null;

        IReadOnlyList<IStorageFolder> picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose where to save this download",
            AllowMultiple = false,
            SuggestedStartLocation = start
        }).ConfigureAwait(true);

        // Places without a path on disk (a phone, "This PC") have no local path to save to.
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } path)
        {
            TryChoose(path);
        }
    }

    /// <summary>A category folder is only created by its first download, so start from its parent until then.</summary>
    private static string? NearestExistingFolder(string? folder)
    {
        while (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder);
        }

        return string.IsNullOrWhiteSpace(folder) ? null : folder;
    }

    /// <summary>
    /// Writes and removes an empty file, because a folder that can be opened is often not one PDM may
    /// write to (C:\Program Files, a read-only share). Better to say so here than to fail the download.
    /// </summary>
    private static string? DescribeProblem(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, $".pdm-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return $"Windows does not let PDM save in {folder}. Choose another folder.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return $"PDM cannot save in {folder}. Choose another folder.";
        }
    }
}
