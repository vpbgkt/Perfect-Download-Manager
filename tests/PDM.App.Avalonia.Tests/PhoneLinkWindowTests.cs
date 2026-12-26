using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PDM.App.Avalonia.Views;
using PDM.Core.Models;
using PDM.Core.Persistence;
using PDM.PhoneLinks;
using PDM.PhoneLinks.Tests;

namespace PDM.App.Avalonia.Tests;

/// <summary>Pairing a phone, the list of phones, and the list of links that waited.</summary>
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

        window.GetLogicalDescendants().OfType<CheckBox>().Single(c => c.Name == "AskBox").IsChecked = true;

        Assert.True(_settings.AskBeforeOpeningPhoneLinks);
        await UntilAsync(() => File.Exists(_settingsPath));
        window.Close();
    }

    [AvaloniaFact]
    public void Waiting_links_are_listed_and_open_only_when_asked()
    {
        var opened = new List<PhoneLink>();
        PhoneLink[] links =
        [
            new("1", new Uri("https://www.example.com/a-very-long-address/that-does-not-fit/on-one-line/of-this-window/index.html?id=1"), "Pixel 9", DateTimeOffset.Now),
            new("2", new Uri("https://example.org/setup.zip"), "Pixel 9", DateTimeOffset.Now)
        ];
        var window = new PhoneInboxWindow(_service, opened.Add);
        window.Show(links);
        UiSnapshot.ApplyAppTheme(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(opened);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "2 links from your phone");
        UiSnapshot.Save(window, "phone-inbox");

        window.GetVisualDescendants().OfType<Button>().Last(b => b.Content as string == "Open")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(["2"], opened.Select(l => l.Id));
        window.Close();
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

    private PhoneLinksWindow Open()
    {
        var window = new PhoneLinksWindow(_service, _settings, new JsonSettingsStore(_settingsPath));
        UiSnapshot.ApplyAppTheme(window);
        window.Show();
        return window;
    }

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
