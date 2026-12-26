using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using PDM.App.Avalonia.Views;
using PDM.App.Services;

namespace PDM.App.Avalonia.Tests;

/// <summary>Every dialog that adds a download shows where the file goes and takes another folder.</summary>
public sealed class SaveLocationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pdm-save-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [AvaloniaFact]
    public void Capture_prompt_shows_the_default_folder_and_returns_the_picked_one()
    {
        var dialog = new NewDownloadDialog(new Uri("https://example.com/a.zip"), "a.zip", @"C:\Downloads\Compressed");
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();

        Assert.Equal(@"C:\Downloads\Compressed", Text(dialog, "FolderText"));
        Assert.Null(dialog.ChosenFolder); // the manager keeps sorting by file type

        Assert.True(Picker(dialog).TryChoose(_folder));

        Assert.Equal(_folder, dialog.ChosenFolder);
        Assert.Equal(_folder, Text(dialog, "FolderText"));
        UiSnapshot.Save(dialog, "new-download-custom-folder");
        dialog.Close();
    }

    [AvaloniaFact]
    public void Use_default_goes_back_to_the_default_folder()
    {
        var dialog = new NewDownloadDialog(new Uri("https://example.com/a.zip"), "a.zip", @"C:\Downloads\Compressed");
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();
        Assert.True(Picker(dialog).TryChoose(_folder));

        dialog.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ResetButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Null(dialog.ChosenFolder);
        Assert.Equal(@"C:\Downloads\Compressed", Text(dialog, "FolderText"));
        UiSnapshot.Save(dialog, "new-download-default-folder");
        dialog.Close();
    }

    [AvaloniaFact]
    public void A_folder_that_cannot_be_written_to_is_refused_with_a_reason()
    {
        var dialog = new NewDownloadDialog(new Uri("https://example.com/a.zip"), "a.zip", @"C:\Downloads\Compressed");
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();

        Assert.False(Picker(dialog).TryChoose(Path.Combine(_folder, "missing", "folder")));

        Assert.Null(dialog.ChosenFolder);
        Assert.Contains("cannot save", Text(dialog, "ErrorText"));
        UiSnapshot.Save(dialog, "new-download-folder-refused");
        dialog.Close();
    }

    [AvaloniaFact]
    public void Checking_a_folder_leaves_nothing_behind()
    {
        Assert.True(new SaveLocationPicker().TryChoose(_folder));

        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [AvaloniaFact]
    public void Add_dialogs_take_a_folder_and_say_files_are_sorted_by_default()
    {
        var add = new AddDownloadDialog(@"C:\Downloads");
        var bulk = new BulkAddDialog(@"C:\Downloads");
        UiSnapshot.ApplyAppTheme(add);
        add.Show();
        UiSnapshot.ApplyAppTheme(bulk);
        bulk.Show();

        Assert.Equal(@"C:\Downloads (sorted by file type)", Text(add, "FolderText"));
        Assert.Equal(@"C:\Downloads (sorted by file type)", Text(bulk, "FolderText"));
        Assert.True(Picker(add).TryChoose(_folder));
        Assert.True(Picker(bulk).TryChoose(_folder));

        Assert.Equal(_folder, add.ChosenFolder);
        Assert.Equal(_folder, bulk.ChosenFolder);
        UiSnapshot.Save(add, "add-download-custom-folder");
        UiSnapshot.Save(bulk, "bulk-add-custom-folder");
        add.Close();
        bulk.Close();
    }

    [AvaloniaFact]
    public void Duplicate_prompt_offers_a_folder_for_the_new_copy()
    {
        var copy = new DuplicatePromptCopy("Already downloaded", "You already downloaded this.", "Download again", "Open existing file");
        var dialog = new DuplicatePromptDialog(copy, @"C:\Downloads\Compressed");
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();

        Assert.True(Picker(dialog).IsEffectivelyVisible);
        Assert.Equal("Save a new copy to", Text(dialog, "LabelText"));
        Assert.True(Picker(dialog).TryChoose(_folder));

        Assert.Equal(_folder, dialog.ChosenFolder);
        UiSnapshot.Save(dialog, "duplicate-custom-folder");
        dialog.Close();
    }

    private static SaveLocationPicker Picker(Window dialog) =>
        dialog.GetLogicalDescendants().OfType<SaveLocationPicker>().Single();

    private static string? Text(Window dialog, string name) =>
        dialog.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == name).Text;
}
