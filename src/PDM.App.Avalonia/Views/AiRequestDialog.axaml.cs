using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.App.AiApps;

namespace PDM.App.Avalonia.Views;

/// <summary>Asks whether an AI app may download a file. Closing it any other way than Download means no.</summary>
public partial class AiRequestDialog : Window
{
    /// <summary>
    /// How long Download stays off after the window opens. It opens on its own, in front of whatever the user
    /// is doing, so a click or a space meant for another window must not count as a yes.
    /// </summary>
    internal static readonly TimeSpan AcceptDelay = TimeSpan.FromSeconds(1);

    public AiRequestDialog()
    {
        InitializeComponent();
    }

    public AiRequestDialog(AiPrompt prompt) : this()
    {
        IntroText.Text = $"{prompt.AppName} wants to download a file";
        FileNameText.Text = prompt.FileName;
        SizeText.Text = prompt.SizeBytes is { } size ? Formatting.FormatBytes(size) : "Size unknown";
        SiteText.Text = prompt.Site;
        if (prompt.LinkSite is { } linkSite)
        {
            SiteNote.Text = $"The link is on {linkSite}, which leads there.";
            SiteNote.IsVisible = true;
        }

        SaveLocation.SetDefaultFolder(prompt.Folder);
        SaveLocation.Label = prompt.AppChoseFolder ? $"Save to (chosen by {prompt.AppName})" : "Save to";
        ChecksumText.IsVisible = prompt.HasChecksum;

        string? warning = prompt switch
        {
            { IsProgram: true, IsEncrypted: false } =>
                "This file can run on your PC, and the connection to this site is not secure, so it could be changed on the way. " +
                "Download it only if you asked for it.",
            { IsProgram: true } => "This file can run on your PC. Download it only if you asked for it and know this site.",
            { IsEncrypted: false } => "The connection to this site is not secure, so the file could be changed on the way.",
            _ => null
        };
        WarningText.Text = warning;
        WarningPanel.IsVisible = warning is not null;

        if (prompt.RememberFolder is { } remember)
        {
            RememberText.Text = $"Don't ask again when {prompt.AppName} saves to {remember}. PDM still asks about programs.";
            RememberBox.IsVisible = true;
        }

        Opened += (_, _) => DispatcherTimer.RunOnce(() => AcceptButton.IsEnabled = true, AcceptDelay);
    }

    /// <summary>The user's answer, read once the window has closed.</summary>
    public AiPromptAnswer Answer { get; private set; } = new(false);

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        // "Don't ask again" is about the folder shown, so it does not apply once the user picks another.
        Answer = new AiPromptAnswer(true, SaveLocation.ChosenFolder,
            RememberBox.IsChecked == true && SaveLocation.ChosenFolder is null);
        Close();
    }

    private void OnDecline(object? sender, RoutedEventArgs e) => Close();
}
