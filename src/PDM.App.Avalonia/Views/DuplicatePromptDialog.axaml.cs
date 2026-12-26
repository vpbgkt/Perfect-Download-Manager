using Avalonia.Controls;
using Avalonia.Interactivity;
using PDM.App.Services;

namespace PDM.App.Avalonia.Views;

/// <summary>
/// Three-option "this download already exists" prompt. The wording/labels are supplied by the shared
/// <see cref="DuplicatePrompt.DescribeFor"/>; this window is pure presentation and returns the chosen
/// <see cref="DuplicateChoice"/> via <see cref="Window.ShowDialog{T}"/>, or through <see cref="Choice"/>
/// when shown as its own window for a browser capture.
/// </summary>
public partial class DuplicatePromptDialog : Window
{
    public DuplicatePromptDialog()
    {
        InitializeComponent();
    }

    /// <param name="copy">The wording and button labels.</param>
    /// <param name="newCopyFolder">
    /// Where a new copy goes unless the user picks another folder; null hides the choice.
    /// </param>
    public DuplicatePromptDialog(DuplicatePromptCopy copy, string? newCopyFolder = null) : this()
    {
        if (newCopyFolder is not null)
        {
            SaveLocation.SetDefaultFolder(newCopyFolder);
            SaveLocation.IsVisible = true;
        }

        Title = copy.Title;
        MessageText.Text = copy.Message;
        PrimaryButton.Content = copy.Primary;
        SecondaryButton.Content = copy.Secondary;
    }

    /// <summary>The folder the user picked for a new copy, or null when they left the default.</summary>
    public string? ChosenFolder => SaveLocation.ChosenFolder;

    /// <summary>The button the user pressed; <see cref="DuplicateChoice.Cancel"/> if the window was closed any other way.</summary>
    public DuplicateChoice Choice { get; private set; } = DuplicateChoice.Cancel;

    private void OnPrimary(object? sender, RoutedEventArgs e) => Choose(DuplicateChoice.Primary);

    private void OnSecondary(object? sender, RoutedEventArgs e) => Choose(DuplicateChoice.Secondary);

    private void OnCancel(object? sender, RoutedEventArgs e) => Choose(DuplicateChoice.Cancel);

    private void Choose(DuplicateChoice choice)
    {
        Choice = choice;
        Close(choice);
    }
}
