using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PDM.App.AiApps;
using PDM.App.Avalonia.Views;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.PhoneLinks.Tests;

namespace PDM.App.Avalonia.Tests;

/// <summary>The question PDM asks for an AI app, and the window that connects AI apps.</summary>
public sealed class AiAppWindowTests
{
    private static readonly AiPrompt Prompt = new("Claude Desktop", "model-weights.zip", "files.example.com", null,
        1_610_612_736, @"C:\Users\me\Downloads\Compressed", AppChoseFolder: false, IsProgram: false, HasChecksum: false,
        IsEncrypted: true, RememberFolder: @"C:\Users\me\Downloads\Compressed");

    [AvaloniaFact]
    public async Task Download_works_only_after_the_user_could_have_read_the_question()
    {
        AiRequestDialog dialog = Open(Prompt);
        Button accept = Find<Button>(dialog, "AcceptButton");
        Assert.False(accept.IsEnabled);
        Assert.False(accept.IsDefault);
        UiSnapshot.Save(dialog, "ai-request");

        await UntilAsync(() => accept.IsEnabled);
        Find<CheckBox>(dialog, "RememberBox").IsChecked = true;
        accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(new AiPromptAnswer(true, null, Remember: true), dialog.Answer);
    }

    [AvaloniaFact]
    public void Closing_or_escape_means_no()
    {
        AiRequestDialog closed = Open(Prompt);
        closed.Close();
        Assert.False(closed.Answer.Accepted);

        AiRequestDialog escaped = Open(Prompt);
        escaped.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(escaped.IsVisible);
        Assert.False(escaped.Answer.Accepted);
    }

    [AvaloniaFact]
    public void Programs_and_insecure_links_come_with_a_warning_and_no_shortcut()
    {
        AiRequestDialog dialog = Open(Prompt with
        {
            FileName = "a-rather-long-name-for-an-installer-that-does-not-fit-on-one-line-of-the-window-setup.exe",
            LinkSite = "short.example", IsProgram = true, IsEncrypted = false, HasChecksum = true, AppChoseFolder = true,
            RememberFolder = null
        });
        UiSnapshot.Save(dialog, "ai-request-program");

        Assert.True(Find<Border>(dialog, "WarningPanel").IsVisible);
        Assert.Contains("can run on your PC", Find<TextBlock>(dialog, "WarningText").Text);
        Assert.Contains("not secure", Find<TextBlock>(dialog, "WarningText").Text);
        Assert.Contains("short.example", Find<TextBlock>(dialog, "SiteNote").Text);
        Assert.False(Find<CheckBox>(dialog, "RememberBox").IsVisible);
        dialog.Close();
    }

    [AvaloniaFact]
    public async Task Apps_are_listed_with_what_they_may_do()
    {
        string root = Directory.CreateTempSubdirectory("pdm-ai-ui-").FullName;
        var settings = new AppSettings { DefaultDownloadDirectory = root };
        var client = new HttpClient(new Offline());
        await using (var manager = new DownloadManager(
            new DownloadEngine(new RemoteFileInspector(client), new JsonSidecarStateStore(root), client),
            new SqliteDownloadRepository(Path.Combine(root, "d.db")), settings))
        {
            var store = new AiAppsStore(new MemorySecrets(), NullLogger.Instance);
            string file = Path.Combine(root, "mcp.json");
            var pack = new AiPack(client, "", new Uri("https://updates.example/manifest.json"), Path.Combine(root, "pack"));
            await using var service = new AiAppsService(manager, store, pack,
                [new JsonAppConnector("claude", "Claude Desktop", "Restart it.", () => [file], "mcpServers"),
                 new JsonAppConnector("cursor", "Cursor", "Restart it.", () => [file], "mcpServers")],
                NullLogger.Instance, "PDM.Test." + Guid.NewGuid().ToString("N"));

            // Off: the switch explains what happens, and a failed download leaves it off.
            var window = new AiAppsWindow(service);
            UiSnapshot.ApplyAppTheme(window);
            window.Show();
            Assert.False(Find<StackPanel>(window, "AppsPanel").IsVisible);
            Assert.True(Find<Border>(window, "WebNote").IsEffectivelyVisible); // before anybody switches it on
            UiSnapshot.Save(window, "ai-apps-off");
            Find<Button>(window, "SwitchButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find<TextBlock>(window, "ResultText").IsVisible);
            Assert.False(store.Enabled);

            // On, with one app connected.
            await store.SetEnabledAsync(true);
            await store.AddAsync("claude", "Claude Desktop");
            await UntilAsync(() => Rows(window).Any(r => r.IsConnected));
            Assert.Equal(["Disconnect", "Connect"], Rows(window).Select(r => r.ButtonText));
            UiSnapshot.Save(window, "ai-apps-on");

            // The user allows folders up front, and takes one back.
            await window.AllowFolderAsync(service.Entries[0], @"C:\Windows\System32");
            Assert.StartsWith("PDM cannot allow that folder", Find<TextBlock>(window, "ResultText").Text);
            await window.AllowFolderAsync(service.Entries[0], @"C:\Users\me\project");
            await window.AllowFolderAsync(service.Entries[0], @"D:\");
            await UntilAsync(() => Folders(window).SequenceEqual([@"C:\Users\me\project", @"D:\"]));
            UiSnapshot.Save(window, "ai-apps-folders");
            window.RequestedThemeVariant = ThemeVariant.Dark;
            UiSnapshot.Save(window, "ai-apps-folders-dark");
            window.RequestedThemeVariant = ThemeVariant.Light;

            Button? remove = null;
            await UntilAsync(() => (remove = window.GetVisualDescendants().OfType<Button>().SingleOrDefault(
                b => AutomationProperties.GetName(b) == @"Ask again when Claude Desktop saves in D:\")) is not null);
            remove!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Folders(window).SequenceEqual([@"C:\Users\me\project"]));

            Find<TextBox>(window, "OtherName").Text = "My agent";
            Find<Button>(window, "OtherButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find<StackPanel>(window, "ManualPanel").IsVisible);
            Assert.Contains("PERFECTDM_KEY", Find<TextBox>(window, "ManualJson").Text);
            UiSnapshot.Save(window, "ai-apps-manual");
            window.Close();
        }

        Directory.Delete(root, recursive: true);
    }

    private static AiAppRow[] Rows(Window window) =>
        (Find<ItemsControl>(window, "AppsList").ItemsSource as AiAppRow[]) ?? [];

    private static IEnumerable<string> Folders(Window window) =>
        Rows(window).SelectMany(row => row.Folders).Select(row => row.Folder);

    private static AiRequestDialog Open(AiPrompt prompt)
    {
        var dialog = new AiRequestDialog(prompt);
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();
        return dialog;
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetLogicalDescendants().OfType<T>().Single(c => c.Name == name);

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(condition());
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline", null, HttpStatusCode.NotFound);
    }
}
