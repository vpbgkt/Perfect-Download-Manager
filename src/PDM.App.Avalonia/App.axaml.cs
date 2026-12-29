using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PDM.App.Avalonia.Services;
using PDM.App.Avalonia.Views;
using PDM.App.Services;
using PDM.App.ViewModels;
using PDM.Core.Util;
using PDM.Infrastructure;
using PDM.Licensing;
using PDM.Platform.Windows;

namespace PDM.App.Avalonia;

/// <summary>
/// The Avalonia <see cref="Application"/>. Enforces single-instance, builds the shared composition
/// root (<see cref="AppHost"/>) with the Windows platform implementations, creates the main window
/// bound to the shared <see cref="MainViewModel"/>, wires the per-download popups, the tray icon, and
/// the browser-capture pipeline, and disposes everything on shutdown.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// Passed by the browser's native host when it has to start PDM to hand a captured download over.
    /// PDM then starts in the tray without its main window, so the user sees only the download prompt
    /// and popup; the main window opens from the tray icon or by launching PDM again.
    /// </summary>
    public const string BackgroundArgument = "--background";

    private static readonly Uri IconUri = new("avares://PDM/Assets/pdm.ico");

    /// <summary>The composition root; set during <see cref="OnFrameworkInitializationCompleted"/>.</summary>
    public static AppHost? Host { get; private set; }

    private SingleInstance? _singleInstance;
    private PopupManager? _popupManager;
    private BrowserCaptureService? _capture;
    private PhoneLinkHandler? _phoneLinks;
    private TrayIcon? _trayIcon;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private Func<MainWindow>? _createMainWindow;
    private MainWindow? _mainWindow;
    private ShutdownMode _closeWithWindow;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>
    /// Tells the user how the update they started went. A failed update used to restart the old
    /// version with no word at all, so it looked as if clicking Update did nothing.
    /// </summary>
    private static void ReportUpdateOutcome(PDM.Updater.UpdateOutcome outcome, AvaloniaNotifier notifier)
    {
        string current = UpdateOrchestrator.CurrentVersion.ToString(3);
        if (outcome.Succeeded)
        {
            // Only confirm when this is actually the version that was installed.
            if (outcome.Version is null || outcome.Version.StartsWith(current, StringComparison.Ordinal))
            {
                notifier.ShowSuccess("PDM updated", $"You're now on version {current}.");
            }

            return;
        }

        string version = string.IsNullOrWhiteSpace(outcome.Version) ? "the new version" : $"version {outcome.Version}";
        var dialog = new MessageDialog("Update not installed",
            $"PDM couldn't install {version}. {outcome.Error}\n\n" +
            $"You're still on version {current}, and it keeps working. Use \"Update now\" to try again. " +
            "If it keeps failing, download the installer from perfectdownloadmanager.com.");
        _ = new AttentionPin(dialog).ShowUnownedAsync();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool startInBackground = desktop.Args?.Any(arg =>
                string.Equals(arg, BackgroundArgument, StringComparison.OrdinalIgnoreCase)) == true;

            // Single instance per user: a second launch surfaces the running window and exits.
            _singleInstance = new SingleInstance();
            if (!_singleInstance.IsFirstInstance)
            {
                // A background start only exists to hand a download over, which the native host
                // retries against the running instance's pipe. It must never open that instance's
                // main window.
                if (!startInBackground)
                {
                    _singleInstance.ActivateExisting();
                }

                _singleInstance.Dispose();
                _singleInstance = null;
                desktop.Shutdown(0);
                return;
            }

            var notifier = new AvaloniaNotifier();
            var dispatcher = new AvaloniaUiDispatcher();

            // The composition root does only local work on startup (no network) and uses
            // ConfigureAwait(false) throughout, so blocking here does not deadlock the UI thread.
            var licenseStore = new DpapiLicenseStore(AppPaths.LicenseFile);
            // DPAPI-encrypted, current-user store for the browser sign-in of downloads that need one.
            var secretStore = new WindowsSecretStore(Path.Combine(AppPaths.Root, "secrets"));
            Host = AppHost.CreateAsync(notifier, licenseStore, new SevenZipArchiveExtractor(), secretStore, new WindowsUserPath())
                .GetAwaiter().GetResult();

            // Finish what an update left for the app to do (swap in the new native host, remove the
            // files the update moved aside) BEFORE the browser integration registers the native host
            // below, and collect the update's outcome to show once the window exists.
            PDM.Updater.UpdateOutcome? updateOutcome =
                UpdateOrchestrator.FinishPendingInstall(Host.LoggerFactory.CreateLogger("PDM.Updates"));

            // Apply the saved appearance preferences at startup (theme variant + accent colour).
            ThemeApplier.ApplyAccent(Host.Settings.AccentColor);
            ThemeApplier.Apply(Host.Settings.Theme);

            var mainViewModel = new MainViewModel(Host, dispatcher);
            _popupManager = BuildPopupManager(Host, notifier, dispatcher);
            _popupManager.Start();
            mainViewModel.PopupManager = _popupManager;

            _desktop = desktop;
            _createMainWindow = () => new MainWindow(mainViewModel, notifier)
            {
                Icon = new WindowIcon(AssetLoader.Open(IconUri))
            };
            _mainWindow = CreateMainWindow();
            _closeWithWindow = desktop.ShutdownMode;
            RefreshKeepRunning();

            if (startInBackground)
            {
                // No MainWindow yet, or the lifetime would show it on startup. Until the user opens
                // it, PDM lives in the tray, so closing the last download popup must not exit it.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            }
            else
            {
                desktop.MainWindow = _mainWindow;
                desktop.ShutdownMode = NormalShutdownMode;
            }

            // "Show existing" on a captured duplicate opens that download's popup, not the dashboard.
            var prompts = new DownloadPrompts(Host, notifier, revealDownload: mainViewModel.RevealExisting);
            _capture = new BrowserCaptureService(Host, notifier, prompts);
            _capture.Start();

            if (Host.PhoneLinks is { } phoneLinks)
            {
                _phoneLinks = new PhoneLinkHandler(Host, phoneLinks, prompts);
                _phoneLinks.Start();
            }

            // In the background: it may download an update for its helper.
            _ = Host.AiApps?.StartAsync(new AiPromptView());

            if (updateOutcome is not null)
            {
                Dispatcher.UIThread.Post(() => ReportUpdateOutcome(updateOutcome, notifier));
            }

            _trayIcon = BuildTrayIcon(desktop);
            _singleInstance.ListenForActivation(() => Dispatcher.UIThread.Post(ShowMainWindow));

            desktop.ShutdownRequested += (_, _) =>
            {
                _trayIcon?.Dispose();
                _capture?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _phoneLinks?.Dispose();
                _popupManager?.Dispose();
                mainViewModel.Dispose();
                Host?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Host = null;
                _singleInstance?.Dispose();
                _singleInstance = null;
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Wires the per-download popup lifecycle. The window factory builds a fully-wired popup (shared
    /// view-model + Avalonia window) for a given download and shows it; the manager owns routing. The
    /// view-model's async confirm-cancel delegate calls back into the window, so the window is
    /// captured and assigned after construction.
    /// </summary>
    private static PopupManager BuildPopupManager(AppHost host, AvaloniaNotifier notifier, AvaloniaUiDispatcher dispatcher)
    {
        PopupManager? popupManager = null;

        IDownloadPopup PopupFactory(ManagedDownload managed)
        {
            DownloadPopupWindow? window = null;
            var viewModel = new DownloadPopupViewModel(
                managed,
                host.DownloadManager,
                confirmCancel: message => window!.ConfirmCancelAsync(message),
                showError: message => notifier.ShowError("Download", message),
                uiDispatcher: action => global::Avalonia.Threading.Dispatcher.UIThread.Post(action))
            {
                IsLimitedPlan = host.IsLimitedMode
            };

            window = new DownloadPopupWindow(viewModel, id => popupManager!.NotifyPopupClosed(id));
            window.Show();
            return window;
        }

        popupManager = new PopupManager(
            host.DownloadManager,
            PopupFactory,
            showError: message => notifier.ShowError("Download", message),
            logger: host.LoggerFactory.CreateLogger<PopupManager>(),
            dispatcher: dispatcher);

        return popupManager;
    }

    /// <summary>What closing the main window does: end PDM, or leave it in the notification area.</summary>
    private ShutdownMode NormalShutdownMode =>
        Host?.Settings.KeepRunning == true ? ShutdownMode.OnExplicitShutdown : _closeWithWindow;

    /// <summary>
    /// Applies <see cref="PDM.Core.Models.AppSettings.KeepRunning"/>: at startup (which also corrects the
    /// startup entry after PDM moved to another folder) and when the user changes it.
    /// </summary>
    public void RefreshKeepRunning()
    {
        if (_desktop is null || Host is null)
        {
            return;
        }

        StartupRegistration.Set(Host.Settings.KeepRunning, BackgroundArgument);
        if (_desktop.MainWindow is not null)
        {
            _desktop.ShutdownMode = NormalShutdownMode;
        }
    }

    /// <summary>Opens a link from a phone that the user picked, in the browser or in PDM.</summary>
    public Task OpenPhoneLinkAsync(PDM.PhoneLinks.PhoneLink link) =>
        _phoneLinks is { } handler ? Task.Run(() => handler.OpenAsync(link)) : Task.CompletedTask;

    /// <summary>Builds the notification-area icon with Open/Exit; clicking it surfaces the window.</summary>
    private TrayIcon BuildTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(IconUri)),
            ToolTipText = "Perfect Download Manager",
            IsVisible = true
        };

        var menu = new NativeMenu();
        var open = new NativeMenuItem("Open");
        open.Click += (_, _) => ShowMainWindow();
        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) => desktop.Shutdown();
        menu.Add(open);
        menu.Add(exit);
        tray.Menu = menu;
        tray.Clicked += (_, _) => ShowMainWindow();

        return tray;
    }

    private MainWindow CreateMainWindow()
    {
        MainWindow window = _createMainWindow!();

        // A download popup keeps PDM running after the main window is closed, and a closed window
        // cannot be shown again, so the next request builds a fresh one.
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_mainWindow, window))
            {
                _mainWindow = null;
            }
        };
        return window;
    }

    /// <summary>
    /// Shows the main window and brings it to the front: from the tray icon, or when PDM is launched
    /// again while running. Runs on the UI thread.
    /// </summary>
    private void ShowMainWindow()
    {
        if (_desktop is null || _createMainWindow is null)
        {
            return;
        }

        MainWindow window = _mainWindow ??= CreateMainWindow();
        if (!ReferenceEquals(_desktop.MainWindow, window))
        {
            // First showing after a background start (from then on PDM behaves as if launched
            // normally), or a replacement for a main window the user closed.
            if (_desktop.MainWindow is null)
            {
                _desktop.ShutdownMode = NormalShutdownMode;
            }

            _desktop.MainWindow = window;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
        WindowForeground.TryTakeForeground(window);
    }
}
