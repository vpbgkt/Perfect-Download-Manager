using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PDM.App.Services;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Infrastructure;

namespace PDM.App.ViewModels;

/// <summary>
/// The root view-model for the main window. Owns the observable list of downloads,
/// subscribes to <see cref="DownloadManager"/> events, and exposes commands invoked
/// from the toolbar and per-row context menus.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IAppHost _host;
    private readonly IUiDispatcher _dispatcher;
    // Read on the engine's progress thread (OnProgressUpdated) while added/removed on the UI thread,
    // so it must be a concurrent map: a plain Dictionary can corrupt or throw on a concurrent
    // read-during-write. The observable _all collection stays UI-thread-only.
    private readonly ConcurrentDictionary<Guid, DownloadItemViewModel> _byId = new();
    private readonly ObservableCollection<DownloadItemViewModel> _all = new();

    /// <summary>
    /// The master, unfiltered download collection. The UI head wraps this in its own
    /// framework-specific collection view (WPF <c>CollectionViewSource</c>, Avalonia
    /// <c>DataGridCollectionView</c>) to apply <see cref="FilterItem"/> and status sorting, and
    /// refreshes that view when <see cref="FilterChanged"/> fires. Keeping the filtering policy here
    /// (predicate + empty-state) while leaving the view mechanism to the head is what makes this
    /// view-model UI-framework-agnostic.
    /// </summary>
    public ObservableCollection<DownloadItemViewModel> Items => _all;

    /// <summary>
    /// Raised when the active category or search text changes, so the head can refresh its
    /// collection view. The predicate itself is <see cref="FilterItem"/>.
    /// </summary>
    public event Action? FilterChanged;

    /// <summary>Window title with the running product version, e.g. "Perfect Download Manager 1.0.6".</summary>
    public string AppTitle
    {
        get
        {
            Version? v = typeof(MainViewModel).Assembly.GetName().Version;
            string versionText = v is null ? "1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
            return $"Perfect Download Manager {versionText}";
        }
    }

    [ObservableProperty]
    private CategoryFilterItem _selectedCategory;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private DownloadItemViewModel? _selectedItem;

    /// <summary>
    /// True when a delete action would affect something: any row's selection checkbox is ticked, or a
    /// row is focused. Drives the Delete toolbar button's visibility.
    /// </summary>
    [ObservableProperty] private bool _hasSelection;

    /// <summary>
    /// Toolbar visibility for the Pause action: true only when a download is focused (selected) and
    /// its current state supports pausing. Exposed as a single view-model property rather than a
    /// nested <c>SelectedItem.CanPause</c> path binding so the button reliably collapses to a real
    /// <c>false</c> when nothing is selected (a null path binding would otherwise fall back to the
    /// control's default visibility) and the toolbar has one source of truth for its state.
    /// </summary>
    public bool CanPauseSelected => SelectedItem?.CanPause ?? false;

    /// <summary>
    /// Toolbar visibility for the Resume action: true only when a download is focused (selected) and
    /// its current state supports resuming. See <see cref="CanPauseSelected"/> for the rationale.
    /// </summary>
    public bool CanResumeSelected => SelectedItem?.CanResume ?? false;

    /// <summary>True when the filtered list is empty; drives the empty-state overlay.</summary>
    [ObservableProperty] private bool _isListEmpty;

    /// <summary>Human-readable line shown as the empty-state title.</summary>
    [ObservableProperty] private string _emptyStateTitle = string.Empty;

    /// <summary>Second-line hint under the empty-state title.</summary>
    [ObservableProperty] private string _emptyStateHint = string.Empty;

    /// <summary>Categories shown in the sidebar. The first entry is the "All Downloads" view.</summary>
    public IReadOnlyList<CategoryFilterItem> Categories { get; } = new[]
    {
        CategoryFilterItem.All,
        CategoryFilterItem.For(DownloadCategory.Music),
        CategoryFilterItem.For(DownloadCategory.Video),
        CategoryFilterItem.For(DownloadCategory.Programs),
        CategoryFilterItem.For(DownloadCategory.Documents),
        CategoryFilterItem.For(DownloadCategory.Compressed),
        CategoryFilterItem.For(DownloadCategory.General)
    };

    /// <summary>License banner shown at the top of the main window.</summary>
    public LicenseBannerViewModel LicenseBanner { get; }

    /// <summary>
    /// Backs the sidebar "update available" notice. The head kicks off <see cref="UpdateBannerViewModel.CheckAsync"/>
    /// in the background at startup; the notice stays hidden unless a newer version is found.
    /// </summary>
    public UpdateBannerViewModel UpdateBanner { get; }

    /// <summary>
    /// Reopens (or foregrounds) the per-download popup window for a selected download. Set during
    /// app startup (see <c>App.OnStartup</c>) once the manager has been constructed; left null in
    /// contexts where popups are not wired up, in which case the "Show popup" command is a no-op.
    /// </summary>
    public PopupManager? PopupManager { get; set; }

    /// <summary>
    /// Drives the sidebar "add the browser extension" card. True until the extension has handed PDM
    /// its first download, then false for good (existing installs start false via settings migration).
    /// Clicking the card opens the Browser Setup wizard (wired in the view).
    /// </summary>
    [ObservableProperty] private bool _showBrowserSetupPrompt;

    public MainViewModel(IAppHost host, IUiDispatcher dispatcher)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        LicenseBanner = new LicenseBannerViewModel(host, dispatcher);
        UpdateBanner = new UpdateBannerViewModel(host, dispatcher);

        _showBrowserSetupPrompt = !host.Settings.BrowserExtensionConnected;
        _host.BrowserExtensionConnected += OnBrowserExtensionConnected;

        // Default to the "All Downloads" view.
        _selectedCategory = Categories[0];

        // Seed with anything loaded at startup.
        foreach (ManagedDownload managed in _host.DownloadManager.Downloads)
        {
            AddItem(managed);
        }

        _host.DownloadManager.DownloadAdded += OnDownloadAdded;
        _host.DownloadManager.DownloadChanged += OnDownloadChanged;
        _host.DownloadManager.DownloadRemoved += OnDownloadRemoved;
        _host.DownloadManager.ProgressUpdated += OnProgressUpdated;

        UpdateEmptyState();
    }

    /// <summary>Hides the browser-setup card the moment the extension first connects (off-UI-thread event).</summary>
    private void OnBrowserExtensionConnected() => _dispatcher.Post(() => ShowBrowserSetupPrompt = false);

    /// <summary>
    /// Recomputes <see cref="IsListEmpty"/> plus the empty-state title/hint. The title changes
    /// with the active category so the user always sees "No Videos downloaded yet" (etc.)
    /// rather than a generic empty grid.
    /// </summary>
    private void UpdateEmptyState()
    {
        IsListEmpty = !_all.Any(FilterItem);

        if (!IsListEmpty)
        {
            EmptyStateTitle = string.Empty;
            EmptyStateHint = string.Empty;
            return;
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            EmptyStateTitle = $"No downloads match \"{SearchText}\"";
            EmptyStateHint = "Try a shorter search term or clear the filter.";
            return;
        }

        DownloadCategory? cat = SelectedCategory?.Category;
        if (cat is null)
        {
            EmptyStateTitle = "No downloads yet";
            EmptyStateHint = "Click Add Download or drop a URL here to get started.";
        }
        else
        {
            EmptyStateTitle = $"No {cat.Value} downloaded yet";
            EmptyStateHint = $"Files you add to the {cat.Value} category will appear here.";
        }
    }

    partial void OnSelectedCategoryChanged(CategoryFilterItem value)
    {
        FilterChanged?.Invoke();
        UpdateEmptyState();
    }

    partial void OnSearchTextChanged(string value)
    {
        FilterChanged?.Invoke();
        UpdateEmptyState();
    }

    /// <summary>
    /// The filter predicate applied by the head's collection view: an item is shown when it matches
    /// the selected category and the (optional) search text over file name / source URL.
    /// </summary>
    public bool FilterItem(DownloadItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (SelectedCategory?.Category is { } category && item.Category != category)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchText) &&
            item.FileName.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0 &&
            item.SourceUrl.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return true;
    }

    private void AddItem(ManagedDownload managed)
    {
        if (_byId.ContainsKey(managed.Id))
        {
            return;
        }

        var vm = new DownloadItemViewModel(managed, _dispatcher);
        vm.PropertyChanged += OnItemPropertyChanged;
        _byId[managed.Id] = vm;
        _all.Add(vm);
    }

    /// <summary>Guards <see cref="AllSelected"/>'s setter so applying it to every row does not
    /// recurse back through each row's PropertyChanged into another aggregate recompute.</summary>
    private bool _suppressSelectionSync;

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadItemViewModel.IsSelected))
        {
            UpdateHasSelection();
            return;
        }

        // When the focused download's transfer state changes (e.g. Downloading -> Paused), refresh
        // the toolbar's Pause/Resume visibility so it tracks the live state. Scoped to the selected
        // row so frequent background progress updates on other rows never trigger toolbar work.
        if (ReferenceEquals(sender, SelectedItem) &&
            e.PropertyName is nameof(DownloadItemViewModel.CanPause)
                           or nameof(DownloadItemViewModel.CanResume))
        {
            RaiseToolbarState();
        }
    }

    /// <summary>Re-raises the selection-driven toolbar visibility properties as a group.</summary>
    private void RaiseToolbarState()
    {
        OnPropertyChanged(nameof(CanPauseSelected));
        OnPropertyChanged(nameof(CanResumeSelected));
    }

    private void UpdateHasSelection()
    {
        HasSelection = SelectedItem is not null || _all.Any(i => i.IsSelected);
        if (!_suppressSelectionSync)
        {
            OnPropertyChanged(nameof(AllSelected));
        }
    }

    /// <summary>
    /// Tri-state "select all" bound to the header checkbox: true when every row is ticked, false when
    /// none are, and null (indeterminate) for a partial selection. Setting it ticks or clears every
    /// row's checkbox in one go. Kept here (rather than in code-behind) so the header checkbox drives
    /// selection through a single, testable source of truth.
    /// </summary>
    public bool? AllSelected
    {
        get
        {
            if (_all.Count == 0)
            {
                return false;
            }

            bool all = true;
            bool any = false;
            foreach (DownloadItemViewModel item in _all)
            {
                if (item.IsSelected)
                {
                    any = true;
                }
                else
                {
                    all = false;
                }
            }

            return all ? true : any ? (bool?)null : false;
        }
        set
        {
            // A click cycles the header box to checked or unchecked (never to indeterminate), so treat
            // null as "clear". Apply to every row, then refresh the aggregate once.
            bool select = value == true;
            _suppressSelectionSync = true;
            foreach (DownloadItemViewModel item in _all)
            {
                item.IsSelected = select;
            }
            _suppressSelectionSync = false;

            OnPropertyChanged(nameof(AllSelected));
            UpdateHasSelection();
        }
    }

    partial void OnSelectedItemChanged(DownloadItemViewModel? oldValue, DownloadItemViewModel? newValue)
    {
        UpdateHasSelection();
        RaiseToolbarState();
        ShowPopupCommand.NotifyCanExecuteChanged();
    }

    private void OnDownloadAdded(object? sender, DownloadEventArgs e)
    {
        RunOnUi(() =>
        {
            AddItem(e.Download);
            UpdateEmptyState();
            UpdateHasSelection();
        });
    }

    private void OnDownloadChanged(object? sender, DownloadEventArgs e)
    {
        RunOnUi(() =>
        {
            if (_byId.TryGetValue(e.Download.Id, out DownloadItemViewModel? vm))
            {
                vm.NotifyAll();
            }
        });
    }

    private void OnDownloadRemoved(object? sender, DownloadEventArgs e)
    {
        RunOnUi(() =>
        {
            if (_byId.TryRemove(e.Download.Id, out DownloadItemViewModel? vm))
            {
                vm.PropertyChanged -= OnItemPropertyChanged;
                _all.Remove(vm);
            }
            UpdateEmptyState();
            UpdateHasSelection();
        });
    }

    private void OnProgressUpdated(object? sender, DownloadProgressEventArgs e)
    {
        // Fires on the engine's progress thread up to a few times per second per download. The
        // concurrent map makes the lookup safe from this thread; NotifyProgress marshals only the
        // live-transfer fields to the UI thread (not the full property set) to minimise churn.
        if (_byId.TryGetValue(e.Download.Id, out DownloadItemViewModel? vm))
        {
            vm.NotifyProgress();
        }
    }

    private void RunOnUi(Action action) => _dispatcher.Post(action);

    /// <summary>
    /// Reopens (or brings to the foreground) the per-download popup window for the given download,
    /// falling back to the currently selected row when no explicit item is supplied. Wired to the
    /// toolbar button and the downloads-grid context menu (Requirement 5.4). No-op when popups are
    /// not wired up or no download is targeted.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanShowPopup))]
    private void ShowPopup(DownloadItemViewModel? item)
    {
        DownloadItemViewModel? target = item ?? SelectedItem;
        if (target is null)
        {
            return;
        }

        PopupManager?.ShowPopupFor(target.Id);
    }

    /// <summary>The toolbar button is enabled only when a download row is selected.</summary>
    private bool CanShowPopup(DownloadItemViewModel? item) => (item ?? SelectedItem) is not null;

    [RelayCommand]
    private async Task PauseAsync(DownloadItemViewModel? item)
    {
        if (item is not null)
        {
            await _host.DownloadManager.PauseAsync(item.Id).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ResumeAsync(DownloadItemViewModel? item)
    {
        if (item is not null)
        {
            await _host.DownloadManager.ResumeAsync(item.Id).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes a download from the list, optionally deleting the file(s) from disk.
    /// The confirmation prompt lives in the view; this method performs the action once
    /// the user has confirmed.
    /// </summary>
    public async Task PerformDeleteAsync(DownloadItemViewModel item, bool deleteFiles)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _host.DownloadManager.RemoveAsync(item.Id, deleteFiles).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns an existing download that matches <paramref name="url"/> (already downloaded, partially
    /// downloaded, or in progress), or null when there is no duplicate. Used by the add flow to prompt
    /// the user before starting a redundant transfer.
    /// </summary>
    public DuplicateInfo? FindDuplicate(Uri url) => _host.DownloadManager.FindDuplicate(url);

    /// <summary>Resumes an existing download by id (used by the duplicate prompt's "continue" action).</summary>
    public Task ResumeExistingAsync(Guid id) => _host.DownloadManager.ResumeAsync(id);

    /// <summary>Selects an existing download row by id and reveals its popup, if one is available.</summary>
    public void RevealExisting(Guid id)
    {
        if (_byId.TryGetValue(id, out DownloadItemViewModel? vm))
        {
            SelectedItem = vm;
            PopupManager?.ShowPopupFor(id);
        }
    }

    /// <summary>
    /// Changes (refreshes) the URL of a download. Delegates to <see cref="DownloadManager.ChangeUrlAsync"/>,
    /// which probes the new link and preserves progress only when it is safe to do so; the dialog in
    /// the view interprets the returned <see cref="ChangeUrlResult"/> (including the restart handshake).
    /// </summary>
    public Task<ChangeUrlResult> ChangeUrlAsync(Guid id, string newUrl, string? referrer, ReplaceUrlMode mode)
    {
        if (!Uri.TryCreate(newUrl, UriKind.Absolute, out Uri? uri))
        {
            return Task.FromResult(new ChangeUrlResult(ChangeUrlStatus.Rejected, "Enter a valid http:// or https:// URL."));
        }

        return _host.DownloadManager.ChangeUrlAsync(id, uri, referrer, mode);
    }

    /// <summary>
    /// Exposes the URL of a download so the UI can trigger "Download Again" flow.
    /// This allows re-downloading the same file (useful for getting latest version, retry with different settings, etc.)
    /// </summary>
    public string? GetDownloadUrl(DownloadItemViewModel? item) => item?.SourceUrl;

    [RelayCommand]
    private void OpenFile(DownloadItemViewModel? item)
    {
        if (item is null || !File.Exists(item.DestinationPath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.DestinationPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Missing association is normal; do nothing to avoid nagging.
        }
    }

    [RelayCommand]
    private void OpenFolder(DownloadItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        string? folder = Path.GetDirectoryName(item.DestinationPath);
        if (folder is null || !Directory.Exists(folder))
        {
            return;
        }

        // Use explorer.exe with /select to highlight the completed file when it exists.
        string args = File.Exists(item.DestinationPath) ? $"/select,\"{item.DestinationPath}\"" : $"\"{folder}\"";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Failure to open the shell is non-fatal; leave any error to the OS.
        }
    }

    /// <summary>Outcome of an add-download attempt, so the view can react appropriately.</summary>
    public enum AddResult
    {
        Ok,
        InvalidUrl,
        LooksLikeWebPage,
        Failed
    }

    /// <summary>Details returned by <see cref="AddDownloadAsync"/>.</summary>
    public sealed record AddOutcome(
        AddResult Result,
        Uri? Url = null,
        string? ContentType = null,
        string? ErrorMessage = null);

    /// <summary>
    /// Adds a URL to the queue, returning a structured outcome. If the URL looks like a web
    /// page (Content-Type text/html), <see cref="AddResult.LooksLikeWebPage"/> is returned so
    /// the view can prompt the user for confirmation and hint at the browser extension.
    /// </summary>
    public async Task<AddOutcome> AddDownloadAsync(string url, string? destinationDirectory = null,
        bool allowWebPage = false, OverwritePolicy? overwritePolicy = null,
        RemoteFileInfo? probedInfo = null, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new AddOutcome(AddResult.InvalidUrl);
        }

        try
        {
            ManagedDownload managed = await _host.DownloadManager.AddAsync(uri, destinationDirectory,
                allowWebPage: allowWebPage, overwritePolicy: overwritePolicy, probedInfo: probedInfo,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (_host.Settings.ShowNotifications)
            {
                _host.Notifications.ShowInfo("Download added", managed.FileName);
            }

            return new AddOutcome(AddResult.Ok, uri);
        }
        catch (LikelyWebPageException ex)
        {
            return new AddOutcome(AddResult.LooksLikeWebPage, ex.Url, ex.ContentType);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException)
        {
            return new AddOutcome(AddResult.Failed, uri, ErrorMessage: ex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            return new AddOutcome(AddResult.Failed, uri,
                ErrorMessage: "Windows does not let PDM save in that folder. Choose another one.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        LicenseBanner.Dispose();
        _host.BrowserExtensionConnected -= OnBrowserExtensionConnected;
        foreach (DownloadItemViewModel vm in _all)
        {
            vm.PropertyChanged -= OnItemPropertyChanged;
        }
        _host.DownloadManager.DownloadAdded -= OnDownloadAdded;
        _host.DownloadManager.DownloadChanged -= OnDownloadChanged;
        _host.DownloadManager.DownloadRemoved -= OnDownloadRemoved;
        _host.DownloadManager.ProgressUpdated -= OnProgressUpdated;
    }
}
