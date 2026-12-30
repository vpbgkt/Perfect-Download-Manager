using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PDM.App.Avalonia.Views;
using PDM.Core.Models;
using PDM.Core.Persistence;
using PDM.PhoneLinks;
using PDM.PhoneLinks.Tests;

namespace PDM.App.Avalonia.Tests;

/// <summary>Pairing a phone, the list of phones, and the links that arrive.</summary>
public sealed class PhoneLinkWindowTests : IAsyncLifetime
{
    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"pdm-phone-{Guid.NewGuid():N}.json");
    private readonly FakeRelay _relay = new();
    private readonly AppSettings _settings = new();
    private PhoneLinkService _service = null!;

    public Task InitializeAsync()
    {
        _service = new PhoneLinkService(new MemorySecrets(), NullLogger.Instance, PhoneLinkService.DefaultSite,
            () => new FakeChannel(_relay), TimeProvider.System);
        return _service.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        File.Delete(_settingsPath);
    }

    [AvaloniaFact]
    public async Task Shows_a_code_then_the_paired_phone()
    {
        PhoneLinksWindow window = Open();
        UiSnapshot.Save(window, "phone-links-empty");

        Click(window, "Pair a phone");
        var code = window.GetLogicalDescendants().OfType<QrCodeView>().Single();
        await UntilAsync(() => code.Code is not null);
        Assert.Contains("Works once", Text(window, "CountdownText"));
        UiSnapshot.Save(window, "phone-links-code");

        var phone = new FakePhone(LastAddress().Fragment);
        _relay.Push(phone.Answer("Pixel 9"));
        await UntilAsync(() => _service.Phones.Count == 1);
        await UntilAsync(() => Text(window, "PairingText").StartsWith("Pixel 9 is paired", StringComparison.Ordinal));

        Assert.False(code.IsEffectivelyVisible);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Pixel 9");
        UiSnapshot.Save(window, "phone-links-paired");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Closing_the_window_makes_the_code_useless()
    {
        PhoneLinksWindow window = Open();
        Click(window, "Pair a phone");
        await UntilAsync(() => window.GetLogicalDescendants().OfType<QrCodeView>().Single().Code is not null);

        window.Close();

        await _relay.WaitForAsync("pair-close");
        await UntilAsync(() => _service.Connection == PhoneLinkConnection.Off);
    }

    [AvaloniaFact]
    public async Task Options_are_saved()
    {
        PhoneLinksWindow window = Open();

        window.GetLogicalDescendants().OfType<CheckBox>().Single(c => c.Name == "KeepRunningBox").IsChecked = true;

        Assert.True(_settings.KeepRunning);
        await UntilAsync(() => File.Exists(_settingsPath));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Links_that_arrive_open_only_when_asked_and_stay_as_history()
    {
        await ReceiveAsync("https://www.example.com/a-very-long-address/that-does-not-fit/on-one-line/of-this-window/index.html?id=1",
            "https://example.org/setup.zip");
        var opened = new List<string>();
        var window = new PhoneInboxWindow(_service, link =>
        {
            opened.Add(link.Url.Host);
            return _service.MarkOpenedAsync(link.Id);
        });
        UiSnapshot.ApplyAppTheme(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(opened);
        Assert.Equal("2 new links from your phone", Text(window, "HeadingText"));
        UiSnapshot.Save(window, "phone-inbox");

        Press(window, "Open"); // the newest comes first
        await UntilAsync(() => Text(window, "HeadingText") == "New link from your phone");
        Assert.Equal(["example.org"], opened);
        Assert.True(window.IsVisible);
        Assert.Single(Buttons(window, "Open again"));
        UiSnapshot.Save(window, "phone-inbox-one-opened");

        Buttons(window, "Remove https://www.example.com").Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => !window.IsVisible); // nothing new is left to decide
        Assert.Equal("example.org", Assert.Single(_service.Links).Url.Host);
        Assert.NotNull(_service.Links[0].Opened);
    }

    [AvaloniaFact]
    public async Task Links_are_grouped_by_state_each_with_its_own_color()
    {
        await ReceiveAsync("https://example.com/", "https://example.org/setup.zip", "https://example.net/clip.mp4?quality=hd",
            "https://drive.example.com/file/d/1a2b3c/view", "https://user:pass@files.example.com:8443/report.pdf");
        await _service.MarkSeenAsync(new HashSet<string> { "link-1", "link-2" });
        await _service.MarkOpenedAsync("link-0");

        foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var inbox = new PhoneInboxWindow(_service, _ => Task.CompletedTask) { RequestedThemeVariant = theme };
            UiSnapshot.ApplyAppTheme(inbox);
            inbox.Show();
            Dispatcher.UIThread.RunJobs();
            UiSnapshot.Save(inbox, $"phone-inbox-groups-{theme}");

            PhoneLinkGroup[] groups = inbox.GetLogicalDescendants().OfType<ItemsControl>()
                .Single(c => c.Name == "Groups").ItemsSource!.Cast<PhoneLinkGroup>().ToArray();
            Assert.Equal(["New", "Not opened", "Opened"], groups.Select(g => g.Title));
            // The site stands alone, without a sign-in part that could pass for another site.
            Assert.Equal(["files.example.com:8443", "drive.example.com"], groups[0].Rows.Select(r => r.Site));
            Assert.Equal(["example.net", "example.org"], groups[1].Rows.Select(r => r.Site));
            Assert.Equal(["example.com"], groups[2].Rows.Select(r => r.Site));
            Assert.False(groups[2].First.HasRest);

            // A document, a web page, a video and an archive look different, and each group has one color.
            Assert.Equal(4, groups[0].Rows.Concat(groups[1].Rows).Select(r => r.Glyph).Distinct().Count());
            string[] colors = inbox.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("tile") && b.DataContext is PhoneLinkRow)
                .Select(b => ((ISolidColorBrush)b.Background!).Color.ToString()).ToArray();
            Assert.Equal(5, colors.Length);
            Assert.Equal(3, colors.Distinct().Count());
            Assert.Equal(colors[0], colors[1]);
            Assert.Equal(colors[2], colors[3]);

            PhoneLinksWindow recent = Open(theme);
            Dispatcher.UIThread.RunJobs();
            UiSnapshot.Save(recent, $"phone-links-groups-{theme}");
            recent.Close();
            Assert.Equal(2, _service.Links.Count(l => l.IsNew));

            if (theme == ThemeVariant.Light)
            {
                continue; // closing it marks the new links as seen, which would change the next round
            }

            inbox.Close();
        }
    }

    [AvaloniaFact]
    public async Task The_code_takes_the_place_of_the_links_while_it_is_on_show()
    {
        await ReceiveAsync("https://example.com/1");
        PhoneLinksWindow window = Open();
        Assert.Single(Buttons(window, "Open"));

        Click(window, "Pair a phone");
        await UntilAsync(() => window.GetLogicalDescendants().OfType<QrCodeView>().Single().IsEffectivelyVisible);

        Assert.Empty(Buttons(window, "Open"));
        UiSnapshot.Save(window, "phone-links-code-with-links");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Closing_the_window_opens_nothing_and_keeps_the_links()
    {
        await ReceiveAsync("https://example.com/1", "https://example.com/2");
        var window = new PhoneInboxWindow(_service, _ => throw new InvalidOperationException("Nobody asked for it."));
        window.Show();

        window.Close();
        await UntilAsync(() => _service.Links.All(l => !l.IsNew));

        PhoneLinksWindow recent = Open();
        Assert.Equal(2, Buttons(recent, "Open").Count());
        UiSnapshot.Save(recent, "phone-links-recent");
        Press(recent, "Clear");
        await UntilAsync(() => _service.Links.Count == 0 && !Buttons(recent, "Open").Any());
        recent.Close();
    }

    [AvaloniaFact]
    public void File_from_a_phone_can_go_to_the_browser_instead()
    {
        var dialog = new NewDownloadDialog(new Uri("https://example.com/a.zip"), "a.zip", @"C:\Downloads\Compressed", "Pixel 9");
        UiSnapshot.ApplyAppTheme(dialog);
        dialog.Show();
        Assert.StartsWith("Pixel 9 sent you a file", Text(dialog, "IntroText"));
        UiSnapshot.Save(dialog, "new-download-from-phone");

        Click(dialog, "Open in browser");

        Assert.Equal(NewDownloadChoice.OpenInBrowser, dialog.Choice);
    }

    private PhoneLinksWindow Open(ThemeVariant? theme = null)
    {
        var window = new PhoneLinksWindow(_service, _settings, new JsonSettingsStore(_settingsPath), _ => Task.CompletedTask)
        {
            RequestedThemeVariant = theme,
        };
        UiSnapshot.ApplyAppTheme(window);
        window.Show();
        return window;
    }

    /// <summary>Pairs a phone and lets it send these links.</summary>
    private async Task ReceiveAsync(params string[] links)
    {
        PhonePairing pairing = await _service.BeginPairingAsync();
        var phone = new FakePhone(pairing.Address.Fragment);
        _relay.Push(phone.Answer("Pixel 9"));
        await UntilAsync(() => _service.Phones.Count == 1);
        _relay.PushLinks(links.Select((link, i) => phone.Link(link, $"link-{i}")).ToArray());
        await UntilAsync(() => _service.Links.Count == links.Length);
    }

    /// <summary>The buttons the user can see with this text or, for an icon, a spoken name that starts with it.</summary>
    private static IEnumerable<Button> Buttons(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && (b.Content is string content
            ? content == text
            : AutomationProperties.GetName(b)?.StartsWith(text, StringComparison.Ordinal) == true));

    private static void Press(Window window, string content) =>
        Buttons(window, content).First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private Uri LastAddress() => _service.CurrentPairing!.Address;

    private static void Click(Window window, string content) =>
        window.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == content)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string Text(Window window, string name) =>
        window.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == name).Text ?? string.Empty;

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(condition());
    }
}
