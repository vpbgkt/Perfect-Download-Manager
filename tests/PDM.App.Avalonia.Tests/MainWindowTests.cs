using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PDM.App.Avalonia.Services;
using PDM.App.Avalonia.Views;
using PDM.App.ViewModels;
using PDM.Core.Models;

namespace PDM.App.Avalonia.Tests;

/// <summary>The main window's toolbar and the menu of the downloads list, with real downloads in it.</summary>
public sealed class MainWindowTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("pdm-main-").FullName;
    private StubHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = new StubHost(_root);
        await AddAsync("holiday.mp4", DownloadStatus.Completed);
        await AddAsync("setup.zip", DownloadStatus.Paused);
        await AddAsync("report.pdf", DownloadStatus.Failed);
        await _host.DownloadManager.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DownloadManager.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [AvaloniaTheory]
    [InlineData(720)] // the smallest PDM allows
    [InlineData(850)] // just above and just below where words disappear
    [InlineData(849)]
    [InlineData(985)]
    [InlineData(984)]
    [InlineData(1000)] // the size PDM opens with
    [InlineData(1270)]
    [InlineData(1269)]
    [InlineData(1366)]
    public void The_toolbar_fits_the_window(double width)
    {
        MainWindow window = Open(width);
        AssertToolbarFits(window);
        UiSnapshot.Save(window, $"main-{width}");

        Select(window, "setup.zip"); // brings Resume, Copy link and Delete
        AssertToolbarFits(window);
        UiSnapshot.Save(window, $"main-{width}-selected");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Copy_link_works_for_finished_and_unfinished_downloads()
    {
        MainWindow window = Open(1000);
        MenuItem copy = window.FindControl<DataGrid>("DownloadsGrid")!.ContextMenu!.Items.OfType<MenuItem>()
            .Single(m => m.Header as string == "Copy link");

        foreach (string name in (string[])["holiday.mp4", "setup.zip", "report.pdf"])
        {
            Select(window, name);
            copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal($"https://files.example.com/{name}?id=1", await ClipboardAsync(window)); // the user's link, not where it led
        }

        window.Close();
    }

    [AvaloniaFact]
    public async Task The_toolbar_copies_every_ticked_link_or_else_the_selected_one()
    {
        MainWindow window = Open(1000);
        Button copy = window.FindControl<Button>("CopyLinkButton")!;
        Assert.False(copy.IsVisible);

        Select(window, "report.pdf");
        Assert.True(copy.IsVisible);
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("https://files.example.com/report.pdf?id=1", await ClipboardAsync(window));

        foreach (DownloadItemViewModel item in Model(window).Items.Where(i => i.FileName != "report.pdf"))
        {
            item.IsSelected = true;
        }

        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string[] links = (await ClipboardAsync(window))!.Split(Environment.NewLine);
        Assert.Equal(["https://files.example.com/holiday.mp4?id=1", "https://files.example.com/setup.zip?id=1"], links.Order());
        window.Close();
    }

    /// <summary>Everything is inside the toolbar, nothing overlaps, and the search box is still usable.</summary>
    private static void AssertToolbarFits(MainWindow window)
    {
        var toolbar = window.FindControl<Grid>("Toolbar")!;
        double end = 0;
        foreach (string name in (string[])["OpenBrowserButton", "AiAppsButton", "SearchBox", "MoreButton"])
        {
            var part = window.FindControl<Control>(name)!;
            double left = part.TranslatePoint(default, toolbar)!.Value.X;
            Assert.True(left >= end - 0.5, $"{name} starts at {left:0} but the part before it ends at {end:0}.");
            end = left + part.Bounds.Width;
        }

        Assert.True(end <= toolbar.Bounds.Width + 0.5, $"The toolbar ends at {end:0} of {toolbar.Bounds.Width:0}.");
        Assert.True(window.FindControl<Control>("SearchBox")!.Bounds.Width >= 100);
    }

    private static async Task<string?> ClipboardAsync(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        return await window.Clipboard!.TryGetTextAsync();
    }

    private Task AddAsync(string name, DownloadStatus status) => _host.Repository.UpsertAsync(new DownloadState
    {
        SourceUrl = $"https://files.example.com/{name}?id=1",
        EffectiveUrl = $"https://cdn.example.net/{name}",
        DestinationPath = Path.Combine(_root, name),
        TotalBytes = 1_048_576,
        Status = status
    });

    private MainWindow Open(double width)
    {
        var window = new MainWindow(new MainViewModel(_host, new AvaloniaUiDispatcher()), new AvaloniaNotifier())
        {
            Width = width,
            Height = 620
        };
        UiSnapshot.ApplyAppTheme(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static MainViewModel Model(MainWindow window) => (MainViewModel)window.DataContext!;

    private static void Select(MainWindow window, string name)
    {
        Model(window).SelectedItem = Model(window).Items.Single(i => i.FileName == name);
        Dispatcher.UIThread.RunJobs();
    }
}
