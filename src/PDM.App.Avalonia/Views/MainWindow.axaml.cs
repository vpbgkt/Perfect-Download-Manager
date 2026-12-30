using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PDM.App.Avalonia.Converters;
using PDM.App.Avalonia.Services;
using PDM.App.Services;
using PDM.App.ViewModels;
using PDM.Core.Models;
using PDM.Platform;
using PDM.Platform.Windows;

namespace PDM.App.Avalonia.Views;

/// <summary>
/// Main application window for the Avalonia head. Hosts the categories sidebar, toolbar, and the
/// downloads list. Binds to the shared <see cref="MainViewModel"/> with compiled bindings; the
/// framework-specific collection view (filter + refresh) and notification manager are wired here.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>App icon shown next to each download row. Loaded once and shared across all rows.</summary>
    public static Bitmap AppIcon { get; } =
        new Bitmap(AssetLoader.Open(new Uri("avares://PDM/Assets/pdm-logo.png")));

    private readonly MainViewModel _viewModel;
    private readonly AvaloniaNotifier _notifier;
    private readonly DataGridCollectionView _downloadsView;

    // Parameterless constructor for the XAML designer / tooling only.
    public MainWindow() : this(null!, new AvaloniaNotifier())
    {
    }

    public MainWindow(MainViewModel viewModel, AvaloniaNotifier notifier)
    {
        _viewModel = viewModel;
        _notifier = notifier;
        DataContext = _viewModel;
        InitializeComponent();

        // Wrap the shared master collection in a DataGridCollectionView and apply the view-model's
        // filter predicate; refresh it whenever the category/search filter changes. This keeps the
        // filtering policy in the shared VM while the view mechanism stays in the head.
        _downloadsView = new DataGridCollectionView(_viewModel.Items)
        {
            Filter = o => o is DownloadItemViewModel item && _viewModel.FilterItem(item)
        };
        // Always show the most recent downloads on top. A comparer (rather than a reflection-based
        // property path) keeps this NativeAOT-safe.
        _downloadsView.SortDescriptions.Add(
            DataGridSortDescription.FromComparer(new RecencyComparer()));

        // A DataGridCollectionView makes its first row the "current" item, and the DataGrid mirrors
        // that currency into SelectedItem through the two-way binding. Left as-is the window would
        // open with the newest download silently selected, which is what surfaced the Delete button
        // before the user had picked anything. Clearing the current item keeps the selection-driven
        // toolbar empty until the user actually selects a row.
        _downloadsView.MoveCurrentToPosition(-1);
        DownloadsGrid.ItemsSource = _downloadsView;
        _viewModel.FilterChanged += OnFilterChanged;

        // In-app toast notifications are shown through a window-hosted manager.
        _notifier.Attach(new WindowNotificationManager(this) { MaxItems = 3 });

        // Keep the header "select all" checkbox in sync with the view-model's tri-state aggregate.
        // Done in code-behind because a column header is outside compiled-binding scope.
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncSelectAllCheckBox();

        // Clear the focused selection when the user clicks off the rows - anywhere in the window's
        // neutral chrome (sidebar, header bar, empty toolbar space, card padding), not just inside
        // the downloads pane. Registered on the window root as a tunneling handler with
        // handledEventsToo because the DataGrid marks pointer presses handled, which would otherwise
        // stop a normal bubbling handler from ever firing.
        AddHandler(InputElement.PointerPressedEvent, OnGlobalPointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);

        InitializeBrowserMenu();

        // First-run welcome: fires when the main window is first shown (including the first time it is
        // surfaced from a background/tray start), so the dialog centres on a visible window.
        Opened += OnFirstShown;

        // Silently check for updates shortly after launch so the sidebar can surface a gentle,
        // non-blocking notice when a newer version exists. Fire-and-forget with a small delay so it
        // never competes with window startup work; failures stay silent (the manual "Check for
        // updates" action still reports problems).
        _ = CheckForUpdatesInBackgroundAsync();
    }

    /// <summary>Runs the background update check a few seconds after startup (best-effort, silent).</summary>
    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            await _viewModel.UpdateBanner.CheckAsync().ConfigureAwait(true);
        }
        catch
        {
            // Best-effort background check: never surface startup failures to the user.
        }
    }

    /// <summary>Opens the PDM official website in the user's default browser. Wired to the
    /// sidebar brand (logo + wordmark).</summary>
    private void OnOpenWebsite(object? sender, RoutedEventArgs e) =>
        OpenExternal("https://perfectdownloadmanager.com", "Open website");

    /// <summary>Opens the PDM WhatsApp channel. Wired to the sidebar Community badge and the More
    /// flyout. Uses the same error toast as the other external links.</summary>
    private void OnOpenChannel(object? sender, RoutedEventArgs e) =>
        OpenExternal(SupportLinks.WhatsAppChannelUrl, "PDM channel");

    /// <summary>Opens the "Help or report a problem" feedback form in the user's default browser.
    /// Wired to the More flyout item.</summary>
    private void OnHelpOrReport(object? sender, RoutedEventArgs e) =>
        OpenExternal("https://forms.gle/V6H35fHA3ViKgsgU6", "Help or report a problem");

    /// <summary>
    /// Launches an https URL through the OS shell (default browser). Failures show an in-app toast
    /// rather than throw, so a missing or misconfigured default browser never crashes the app.
    /// </summary>
    private void OpenExternal(string url, string errorTitle)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            _notifier.ShowError(errorTitle, "Could not open the link in your default browser.");
        }
    }

    /// <summary>
    /// Opens the update window for the version the background check found. Wired to the sidebar
    /// "Update now" button; a no-op if the manifest is somehow gone (e.g. superseded).
    /// </summary>
    private async void OnOpenUpdate(object? sender, RoutedEventArgs e)
    {
        AppHost? host = App.Host;
        if (host is null || _viewModel.UpdateBanner.AvailableManifest is not { } manifest)
        {
            return;
        }

        var orchestrator = new UpdateOrchestrator(host);
        var vm = new UpdateAvailableViewModel(orchestrator, manifest);
        await new UpdateAvailableDialog(vm, orchestrator).ShowDialog<bool>(this).ConfigureAwait(true);
    }

    // ---- Select-all header checkbox (code-behind; AOT-safe) --------------------------------------

    /// <summary>
    /// Toggles the whole-list selection when the header cell is pressed. Acting on <em>press</em>
    /// (and marking it handled) means it works even though the DataGrid column header captures the
    /// pointer afterwards; the display-only checkbox merely mirrors the resulting state.
    /// null/false → select all; true → clear all.
    /// </summary>
    private void OnSelectAllPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _viewModel.AllSelected = _viewModel.AllSelected != true;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.AllSelected))
        {
            SyncSelectAllCheckBox();
        }
    }

    /// <summary>Mirrors the view-model's tri-state selection into the display-only header checkbox.</summary>
    private void SyncSelectAllCheckBox() => SelectAllCheckBox.IsChecked = _viewModel.AllSelected;

    // ---- Free-plan (limited mode) messaging ------------------------------------------------------

    /// <summary>Ensures the gentle "limited speed" notice is shown at most once per app session.</summary>
    private bool _freePlanSpeedNoticeShown;

    /// <summary>
    /// True when the install is in free/limited mode and already at its simultaneous-download limit,
    /// so a download added now will have to queue. Captured <em>before</em> the add so the follow-up
    /// message is accurate (the new download may occupy a slot the instant it is added).
    /// </summary>
    private static bool IsAtFreePlanCapacity()
    {
        AppHost? host = App.Host;
        return host is { IsLimitedMode: true } &&
            host.DownloadManager.RunningCount >= host.DownloadManager.EffectiveMaxSimultaneousDownloads;
    }

    /// <summary>
    /// Shows gentle, non-blocking upgrade messaging after a download is added while the install is in
    /// the free/limited mode (no functional license): a "one at a time" notice when the new download
    /// had to queue behind the simultaneous-download limit, otherwise a one-time speed notice.
    /// </summary>
    private void NotifyFreePlanLimitsOnAdd(bool wasAtCapacity)
    {
        AppHost? host = App.Host;
        if (host is null || !host.IsLimitedMode)
        {
            return;
        }

        if (wasAtCapacity)
        {
            int limit = host.DownloadManager.EffectiveMaxSimultaneousDownloads;
            _notifier.ShowInfo("Free plan limit",
                $"Your plan downloads {limit} file{(limit == 1 ? "" : "s")} at a time. This one will start " +
                "automatically when a slot frees up. Upgrade to Premium to download more at once.");
            return;
        }

        if (!_freePlanSpeedNoticeShown)
        {
            _freePlanSpeedNoticeShown = true;
            _notifier.ShowInfo("Free plan",
                "Downloads use up to 2 connections on the free plan, so speeds are limited. " +
                "Upgrade to Premium for full-speed, parallel downloads.");
        }
    }

    // ---- Open-browser split button: detect installed browsers, list them, remember the choice ----

    private IReadOnlyList<DetectedBrowser> _browsers = Array.Empty<DetectedBrowser>();

    private void InitializeBrowserMenu()
    {
        try
        {
            _browsers = new WindowsBrowserDetector().Detect();
        }
        catch
        {
            _browsers = Array.Empty<DetectedBrowser>();
        }

        var menu = new MenuFlyout();
        if (_browsers.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No browser detected", IsEnabled = false });
        }
        else
        {
            foreach (DetectedBrowser browser in _browsers)
            {
                DetectedBrowser captured = browser;
                var item = new MenuItem { Header = captured.DisplayName };

                // Show each browser's own icon (Chrome, Edge, Firefox, ...) for instant recognition.
                if (FileIconConverter.Instance.Convert(captured.ExecutablePath, typeof(Bitmap), null,
                        System.Globalization.CultureInfo.InvariantCulture) is Bitmap icon)
                {
                    item.Icon = new Image { Source = icon, Width = 18, Height = 18 };
                }

                item.Click += (_, _) => OpenBrowser(captured);
                menu.Items.Add(item);
            }
        }

        OpenBrowserButton.Flyout = menu;
    }

    /// <summary>Primary click: open the remembered browser, else the first detected one.</summary>
    private void OnOpenBrowser(object? sender, RoutedEventArgs e)
    {
        string? preferred = App.Host?.Settings.PreferredBrowserPath;

        // Prefer the remembered browser (match a detected one, or launch its path directly).
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            DetectedBrowser? match = _browsers.FirstOrDefault(
                b => string.Equals(b.ExecutablePath, preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                OpenBrowser(match);
                return;
            }

            if (File.Exists(preferred))
            {
                LaunchBrowser(preferred);
                return;
            }
        }

        DetectedBrowser? first = _browsers.FirstOrDefault();
        if (first is null)
        {
            _notifier.ShowInfo("Open browser", "No web browser was detected on this PC.");
            return;
        }

        OpenBrowser(first);
    }

    private void OpenBrowser(DetectedBrowser browser)
    {
        if (LaunchBrowser(browser.ExecutablePath))
        {
            RememberBrowser(browser.ExecutablePath);
        }
    }

    private bool LaunchBrowser(string executablePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(executablePath) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            _notifier.ShowError("Open browser", "Could not open the selected browser.");
            return false;
        }
    }

    private static void RememberBrowser(string executablePath)
    {
        AppHost? host = App.Host;
        if (host is null)
        {
            return;
        }

        host.Settings.PreferredBrowserPath = executablePath;
        _ = host.SettingsStore.SaveAsync(host.Settings);
    }

    private void OnFilterChanged() => Dispatcher.UIThread.Post(() =>
    {
        // Refresh() resets the view's current item to the first row (which the DataGrid mirrors into
        // SelectedItem). Capture the real selection first, then restore it - or clear it when the
        // selected row no longer passes the active filter - so filtering never fabricates a
        // selection the user didn't make.
        DownloadItemViewModel? previous = _viewModel.SelectedItem;
        _downloadsView.Refresh();
        if (previous is not null && _downloadsView.Contains(previous))
        {
            _downloadsView.MoveCurrentTo(previous);
        }
        else
        {
            _downloadsView.MoveCurrentToPosition(-1);
        }
    });

    /// <summary>
    /// Opens the folder where PDM saves downloads (Settings.DefaultDownloadDirectory, e.g.
    /// %UserProfile%\Downloads with category subfolders) in Explorer. Creates it first so the very first click always
    /// works even before anything has been downloaded.
    /// </summary>
    private void OnOpenDownloadsFolder(object? sender, RoutedEventArgs e)
    {
        string folder = App.Host?.Settings.DefaultDownloadDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PDM");

        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception)
        {
            _notifier.ShowError("Downloads folder", "Could not open the PDM downloads folder.");
        }
    }

    // Expanded/collapsed widths for the sidebar. Collapsed shows icons only; the Border's
    // DoubleTransition animates between the two, and label visibility follows SidebarToggle.IsChecked.
    private const double SidebarExpandedWidth = 202;
    private const double SidebarCollapsedWidth = 52;

    /// <summary>Toggle button: collapse the sidebar to icons only, or expand it back to icons + labels.</summary>
    private void OnToggleSidebar(object? sender, RoutedEventArgs e) =>
        Sidebar.Width = SidebarToggle.IsChecked == true ? SidebarCollapsedWidth : SidebarExpandedWidth;

    /// <summary>The main download folder, shown as the default place to save in the add dialogs.</summary>
    private static string DownloadsRoot =>
        (App.Host?.Settings ?? new AppSettings()).DefaultDownloadDirectory;

    /// <summary>Opens the Add dialog and runs the add flow (duplicate detection + web-page guard).</summary>
    private async void OnAddDownload(object? sender, RoutedEventArgs e)
    {
        var dialog = new AddDownloadDialog(DownloadsRoot);
        string? url = await dialog.ShowDialog<string?>(this).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(url))
        {
            await AddOneAsync(url, dialog.ChosenFolder).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Adds a single URL, mirroring the WPF head: resolve duplicates once (reusing the probe), prompt
    /// on a match, and offer to download anyway when the link looks like a web page.
    /// </summary>
    /// <param name="url">The link to add.</param>
    /// <param name="directory">The folder the user picked, or null for the folder of its file type.</param>
    private async Task AddOneAsync(string url, string? directory)
    {
        AppHost? host = App.Host;

        RemoteFileInfo? probed = null;
        if (host is not null &&
            Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            var (dup, info) = await host.DownloadManager
                .InspectForDuplicateAsync(parsed, referrer: null, candidateFileName: null)
                .ConfigureAwait(true);

            if (dup is not null)
            {
                await DuplicatePrompt.HandleAsync(
                    new AvaloniaDuplicatePromptView(this), host.DownloadManager, dup, parsed,
                    referrer: null, info, reveal: id => _viewModel.RevealExisting(id),
                    directory: directory).ConfigureAwait(true);
                return;
            }

            probed = info;
        }

        // Snapshot the free-plan capacity before adding so the follow-up message is accurate.
        bool wasAtCapacity = IsAtFreePlanCapacity();

        MainViewModel.AddOutcome outcome =
            await _viewModel.AddDownloadAsync(url, directory, probedInfo: probed).ConfigureAwait(true);

        switch (outcome.Result)
        {
            case MainViewModel.AddResult.Ok:
                NotifyFreePlanLimitsOnAdd(wasAtCapacity);
                return;

            case MainViewModel.AddResult.InvalidUrl:
                _notifier.ShowError("Add download",
                    "The URL could not be added. Make sure it is a valid http:// or https:// address.");
                return;

            case MainViewModel.AddResult.LooksLikeWebPage:
                bool downloadAnyway = await ConfirmDialog.ShowAsync(this, "This looks like a web page",
                    "That link points to a web page, not a downloadable file. Download it anyway?")
                    .ConfigureAwait(true);
                if (downloadAnyway)
                {
                    bool wasAtCapacityWeb = IsAtFreePlanCapacity();
                    MainViewModel.AddOutcome pageOutcome =
                        await _viewModel.AddDownloadAsync(url, directory, allowWebPage: true).ConfigureAwait(true);
                    if (pageOutcome.Result == MainViewModel.AddResult.Ok)
                    {
                        NotifyFreePlanLimitsOnAdd(wasAtCapacityWeb);
                    }
                }
                return;

            case MainViewModel.AddResult.Failed:
                _notifier.ShowError("Add download", outcome.ErrorMessage ?? "The URL could not be added.");
                return;
        }
    }

    /// <summary>Removes the selected download after a confirmation prompt (optionally deleting files).</summary>
    private async void OnRemoveSelected(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { } item)
        {
            return;
        }

        var dialog = new DeleteConfirmationDialog($"Remove \"{item.FileName}\" from the list?");
        bool confirmed = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
        if (confirmed)
        {
            await _viewModel.PerformDeleteAsync(item, dialog.DeleteFiles).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Removes every checked download (bulk), falling back to the focused row when nothing is checked.
    /// A single confirmation covers the whole set, with the "also delete files" choice.
    /// </summary>
    private async void OnDeleteSelected(object? sender, RoutedEventArgs e)
    {
        var selected = _viewModel.Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            if (_viewModel.SelectedItem is { } focused)
            {
                selected.Add(focused);
            }
            else
            {
                _notifier.ShowInfo("Delete", "Tick one or more downloads first.");
                return;
            }
        }

        string message = selected.Count == 1
            ? $"Remove \"{selected[0].FileName}\" from the list?"
            : $"Remove {selected.Count} selected downloads from the list?";

        var dialog = new DeleteConfirmationDialog(message);
        bool confirmed = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        bool deleteFiles = dialog.DeleteFiles;
        foreach (DownloadItemViewModel item in selected)
        {
            await _viewModel.PerformDeleteAsync(item, deleteFiles).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Opens the Add Download dialog with the URL from the selected download pre-filled.
    /// Useful for re-downloading a file (e.g., to get the latest version, retry with different
    /// settings, or download to a different location). Uses the same duplicate-detection flow
    /// as a regular add, allowing the user to resume existing or start fresh.
    /// </summary>
    private async void OnDownloadAgain(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { } item)
        {
            _notifier.ShowInfo("Download Again", "Select a download first.");
            return;
        }

        string url = _viewModel.GetDownloadUrl(item) ?? string.Empty;
        if (string.IsNullOrEmpty(url))
        {
            _notifier.ShowError("Download Again", "Could not retrieve the download URL.");
            return;
        }

        // Show the Add Download dialog with the URL pre-filled
        var dialog = new AddDownloadDialog(DownloadsRoot, url);
        string? enteredUrl = await dialog.ShowDialog<string?>(this).ConfigureAwait(true);
        if (enteredUrl is null)
        {
            return;
        }

        // Use the standard add flow which handles duplicates, web page detection, etc.
        await AddOneAsync(enteredUrl, dialog.ChosenFolder).ConfigureAwait(true);
    }

    /// <summary>
    /// Drops words from the toolbar as it gets narrower, least important first, so everything stays inside the
    /// window. Each button keeps its icon and tooltip. The widths leave room for the buttons that appear with a
    /// selection, so nothing jumps when the user picks a download. MainWindowTests checks them.
    /// Set here and not by a style: a style hides a word only after its button was first measured with it.
    /// </summary>
    private void FitToolbar(object? sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        ResumeText.IsVisible = PauseText.IsVisible = CopyLinkText.IsVisible = DeleteText.IsVisible = width >= 1040;
        OpenBrowserText.IsVisible = AiAppsText.IsVisible = width >= 755;
        AddDownloadText.IsVisible = MoreText.IsVisible = width >= 620;
    }

    /// <summary>Copies the link of the download the menu was opened on.</summary>
    private void OnCopyLink(object? sender, RoutedEventArgs e) =>
        _ = CopyLinksAsync(_viewModel.SelectedItem is { } item ? [item] : []);

    /// <summary>Copies the links of the ticked downloads, or of the focused one when nothing is ticked.</summary>
    private void OnCopySelectedLinks(object? sender, RoutedEventArgs e)
    {
        DownloadItemViewModel[] ticked = _viewModel.Items.Where(i => i.IsSelected).ToArray();
        _ = CopyLinksAsync(ticked.Length > 0 || _viewModel.SelectedItem is not { } focused ? ticked : [focused]);
    }

    /// <summary>One link per line, which is also what Bulk add reads.</summary>
    private async Task CopyLinksAsync(IReadOnlyList<DownloadItemViewModel> items)
    {
        string[] links = items.Select(i => i.SourceUrl).Where(link => link.Length > 0).ToArray();
        if (links.Length == 0 || Clipboard is not { } clipboard)
        {
            _notifier.ShowInfo("Copy link", "There is no link to copy.");
            return;
        }

        try
        {
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, links)).ConfigureAwait(true);
            _notifier.ShowSuccess(links.Length == 1 ? "Link copied" : $"{links.Length} links copied",
                links.Length == 1 ? items[0].FileName : "One link per line.");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException)
        {
            // Another program is holding the clipboard.
            _notifier.ShowError("Copy link", "Windows did not let PDM copy. Try again.");
        }
    }

    /// <summary>
    /// Double-clicking a download <em>row</em> opens the file (matches everyday desktop behaviour).
    /// Guarded so double-clicking the column-header bar (or a row's checkbox) never opens anything:
    /// the gesture only counts when it originates inside a <see cref="DataGridRow"/> and not on a
    /// <see cref="CheckBox"/>.
    /// </summary>
    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        // Header taps are not inside a DataGridRow; checkbox taps are for selection, not opening.
        if (source.FindAncestorOfType<DataGridRow>() is null ||
            source.FindAncestorOfType<CheckBox>() is not null)
        {
            return;
        }

        if (_viewModel.SelectedItem is { } item && _viewModel.OpenFileCommand.CanExecute(item))
        {
            _viewModel.OpenFileCommand.Execute(item);
        }
    }

    /// <summary>Extracts the selected completed archive headlessly, then opens the extracted folder.</summary>
    private async void OnExtractAndOpen(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is { } item && App.Host is { } host)
        {
            await ArchiveExtractionRunner.RunAsync(this, host.ArchiveExtractor, item.DestinationPath)
                .ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Clicking anywhere in the window's neutral chrome (sidebar, header bar, empty toolbar space,
    /// card padding, below the last row) clears the focused row selection, so the selection-driven
    /// actions (Delete/Pause/Resume) hide when nothing is meaningfully selected. Clicks on a row, the
    /// scrollbar, or any control that acts on the selection (toolbar/command buttons, menus, the row
    /// checkboxes, text inputs, the category list) are left alone so those interactions keep working.
    /// </summary>
    private void OnGlobalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Nothing focused - nothing to clear (also skips all the tree walking on every click).
        if (_viewModel.SelectedItem is null)
        {
            return;
        }

        if (e.Source is not Visual source)
        {
            return;
        }

        if (source.FindAncestorOfType<DataGridRow>() is not null ||
            source.FindAncestorOfType<ScrollBar>() is not null ||
            source.FindAncestorOfType<Button>() is not null ||
            source.FindAncestorOfType<SplitButton>() is not null ||
            source.FindAncestorOfType<MenuItem>() is not null ||
            source.FindAncestorOfType<CheckBox>() is not null ||
            source.FindAncestorOfType<TextBox>() is not null ||
            source.FindAncestorOfType<ListBox>() is not null)
        {
            return;
        }

        // Clear the collection view's current item, not just the bound SelectedItem. The
        // DataGridCollectionView still marks the previously clicked row as its "current" item, and
        // the DataGrid re-syncs selection from that currency - so setting SelectedItem alone would
        // be immediately undone and the row (plus the selection-driven toolbar) would reappear.
        // Moving the current item to "none" propagates to the grid and back through the binding.
        _downloadsView.MoveCurrentToPosition(-1);
        _viewModel.SelectedItem = null;
    }

    /// <summary>Opens the bulk-add dialog and queues every valid URL the user pasted.</summary>
    private async void OnBulkAdd(object? sender, RoutedEventArgs e)
    {
        var dialog = new BulkAddDialog(DownloadsRoot);
        bool ok = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
        if (!ok || dialog.Urls.Count == 0)
        {
            return;
        }

        bool wasAtCapacity = IsAtFreePlanCapacity();
        int failed = 0;
        int added = 0;
        foreach (Uri url in dialog.Urls)
        {
            MainViewModel.AddOutcome outcome =
                await _viewModel.AddDownloadAsync(url.ToString(), dialog.ChosenFolder).ConfigureAwait(true);
            if (outcome.Result != MainViewModel.AddResult.Ok)
            {
                failed++;
            }
            else
            {
                added++;
            }
        }

        if (failed > 0)
        {
            _notifier.ShowInfo("Add downloads", $"{failed} of {dialog.Urls.Count} URLs could not be added.");
        }

        // A bulk add of several files always exceeds the free-plan simultaneous limit, so surface the
        // gentle upgrade message once for the whole batch.
        if (added > 0)
        {
            NotifyFreePlanLimitsOnAdd(wasAtCapacity || added > 1);
        }
    }

    /// <summary>Opens the change-link dialog for the selected download (rejects completed downloads).</summary>
    private async void OnChangeUrl(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { } item)
        {
            return;
        }

        if (item.Status == DownloadStatus.Completed)
        {
            _notifier.ShowInfo("Change link", "This download has already finished, so its link can't be changed.");
            return;
        }

        var dialog = new ChangeUrlDialog(item.FileName, item.SourceUrl,
            (url, referrer, mode) => _viewModel.ChangeUrlAsync(item.Id, url, referrer, mode));
        bool applied = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
        if (applied)
        {
            _notifier.ShowSuccess("Download link updated", item.FileName);
        }
    }

    /// <summary>
    /// Arms a "refresh link from browser" for the selected download and opens its originating page so
    /// the user can re-trigger the download there; the next matching capture re-links it.
    /// </summary>
    private void OnRefreshFromBrowser(object? sender, RoutedEventArgs e)
    {
        AppHost? host = App.Host;
        if (host is null || _viewModel.SelectedItem is not { } item)
        {
            return;
        }

        if (item.Status == DownloadStatus.Completed)
        {
            _notifier.ShowInfo("Refresh link", "This download has already finished, so there is nothing to refresh.");
            return;
        }

        host.RefreshCoordinator.Arm(item.Id, item.FileName);

        string? target = item.Managed.State.Referrer;
        if (string.IsNullOrWhiteSpace(target))
        {
            target = item.SourceUrl;
        }

        bool opened = false;
        if (!string.IsNullOrWhiteSpace(target) &&
            Uri.TryCreate(target, UriKind.Absolute, out Uri? targetUri) &&
            (targetUri.Scheme == Uri.UriSchemeHttp || targetUri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                opened = true;
            }
            catch (Exception)
            {
                // No default browser / shell failure: fall back to the manual-guidance message.
            }
        }

        _notifier.ShowInfo("Waiting for a fresh link",
            opened
                ? $"Opened the download page in your browser. Start \"{item.FileName}\" again there and PDM will relink it automatically."
                : $"Reopen the page for \"{item.FileName}\" and start the download again within 2 minutes - PDM will relink it automatically.");
    }

    private async void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        AppHost? host = App.Host;
        if (host is null)
        {
            return;
        }

        var vm = new SettingsViewModel(host.Settings, host.SettingsStore, host.MaxConnectionsPerDownloadCap);
        await new SettingsWindow(vm).ShowDialog<bool>(this).ConfigureAwait(true);
    }

    private async void OnOpenLicense(object? sender, RoutedEventArgs e)
    {
        AppHost? host = App.Host;
        if (host is null)
        {
            return;
        }

        var vm = new LicenseViewModel(host.LicenseService, host.License);
        var dialog = new LicenseWindow(vm);
        await dialog.ShowDialog(this).ConfigureAwait(true);

        // Reflect any activation/deactivation back into app state and the banner. Re-read the saved
        // state rather than taking the dialog's last snapshot: after a failed activation attempt
        // that snapshot is the attempt's "invalid key" result, and adopting it dropped the whole app
        // to the unlicensed tier (and an "invalid license" banner) although nothing had changed.
        host.License = await host.LicenseService.GetSnapshotAsync().ConfigureAwait(true);
        _viewModel.LicenseBanner.Refresh();
    }

    private void OnBrowserSetup(object? sender, RoutedEventArgs e) => _ = OpenBrowserSetupAsync();

    /// <summary>Opens the Browser Setup wizard. Shared by the ⋯ menu, the sidebar card and first-run.</summary>
    private Task OpenBrowserSetupAsync()
    {
        string hostExe = Path.Combine(AppContext.BaseDirectory, "pdm-native-host.exe");
        var vm = new BrowserSetupViewModel(
            hostExe,
            new PDM.Platform.Windows.WindowsNativeHostInstaller(),
            new PDM.Platform.Windows.WindowsBrowserDetector());
        return new BrowserSetupWindow(vm).ShowDialog(this);
    }

    /// <summary>AI apps that may ask PDM to download something.</summary>
    private void OnAiApps(object? sender, RoutedEventArgs e)
    {
        if (App.Host?.AiApps is { } aiApps)
        {
            _ = new AiAppsWindow(aiApps).ShowDialog(this);
        }
    }

    /// <summary>The last links from a phone, pairing, and the phones already paired.</summary>
    private void OnPhoneLinks(object? sender, RoutedEventArgs e)
    {
        if (App.Host is { PhoneLinks: { } phoneLinks } host && Application.Current is App app)
        {
            _ = new PhoneLinksWindow(phoneLinks, host.Settings, host.SettingsStore, app.OpenPhoneLinkAsync).ShowDialog(this);
        }
    }

    /// <summary>Sidebar "add the browser extension" card. Same destination as the ⋯ menu item.</summary>
    private void OnOpenBrowserSetupPrompt(object? sender, RoutedEventArgs e) => _ = OpenBrowserSetupAsync();

    /// <summary>
    /// First-run onboarding: shown once (gated by <c>AppSettings.WelcomeShown</c>) the first time a
    /// brand-new install opens its main window. Existing installs have WelcomeShown set true by the
    /// settings migration, so an upgrade never shows this.
    /// </summary>
    private async void OnFirstShown(object? sender, EventArgs e)
    {
        Opened -= OnFirstShown; // once per process
        AppHost? host = App.Host;
        if (host is null || host.Settings.WelcomeShown)
        {
            return;
        }

        host.Settings.WelcomeShown = true;
        try { await host.SettingsStore.SaveAsync(host.Settings).ConfigureAwait(true); }
        catch { /* persisting the flag is best-effort; worst case the welcome shows once more */ }

        var welcome = new WelcomeWindow();
        await welcome.ShowDialog(this).ConfigureAwait(true);
        if (welcome.OpenBrowserSetupRequested)
        {
            await OpenBrowserSetupAsync().ConfigureAwait(true);
        }
    }

    private async void OnCheckForUpdates(object? sender, RoutedEventArgs e)
    {
        AppHost? host = App.Host;
        if (host is null)
        {
            return;
        }

        var orchestrator = new UpdateOrchestrator(host);
        PDM.Updater.UpdateCheckResult result = await orchestrator.CheckAsync().ConfigureAwait(true);

        switch (result.Availability)
        {
            case PDM.Updater.UpdateAvailability.UpToDate:
                _notifier.ShowInfo("Check for updates", "You are running the latest version.");
                break;

            case PDM.Updater.UpdateAvailability.UpdateAvailable:
                var vm = new UpdateAvailableViewModel(orchestrator, result.Manifest!);
                await new UpdateAvailableDialog(vm, orchestrator).ShowDialog<bool>(this).ConfigureAwait(true);
                break;

            case PDM.Updater.UpdateAvailability.CheckFailed:
                _notifier.ShowError("Check for updates", result.Message ?? "Update check failed.");
                break;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.FilterChanged -= OnFilterChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosed(e);
    }

    /// <summary>Orders download rows newest-first by their creation time.</summary>
    private sealed class RecencyComparer : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not DownloadItemViewModel a || y is not DownloadItemViewModel b)
            {
                return 0;
            }

            // Descending: the newest CreatedUtc sorts first.
            return b.CreatedUtc.CompareTo(a.CreatedUtc);
        }
    }
}
