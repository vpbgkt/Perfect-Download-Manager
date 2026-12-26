using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.App.AiApps;

namespace PDM.App.Avalonia.Views;

/// <summary>One app in the list.</summary>
public sealed record AiAppRow(AiAppEntry Entry)
{
    private ConnectedAiApp? Connected => Entry.Connected;

    public string Name => Entry.Name;
    public string ButtonText => Connected is null ? "Connect" : "Disconnect";
    public bool CanAskAgain => Connected is { Folders.Count: > 0 };

    public string Detail => Connected switch
    {
        null => "Not connected",
        { Folders.Count: 0 } => "Connected. PDM asks every time.",
        _ => $"Connected. PDM does not ask for files saved to {string.Join(", ", Connected.Folders)}."
    };

    /// <summary>What a screen reader says for the row's buttons.</summary>
    public string ButtonLabel => $"{ButtonText} {Name}";
    public string AlwaysAskLabel => $"Always ask for {Name}";
}

/// <summary>One line of the activity list.</summary>
public sealed record AiActivityRow(string Text, string When);

/// <summary>Switches AI apps on and off, connects them, and shows what they did.</summary>
public partial class AiAppsWindow : Window
{
    private readonly AiAppsService _service = null!;
    private readonly CancellationTokenSource _closing = new();
    private AiAppManualSetup? _manual;
    private bool _busy;

    public AiAppsWindow()
    {
        InitializeComponent();
    }

    public AiAppsWindow(AiAppsService service) : this()
    {
        _service = service;
        _service.Store.Changed += OnStoreChanged;
        Refresh();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closing.Cancel();
        if (_service is not null)
        {
            _service.Store.Changed -= OnStoreChanged;
        }
    }

    private void OnStoreChanged() => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        bool on = _service.Store.Enabled;
        StateText.Text = _busy ? "One moment..." : on ? "AI apps are on." : "AI apps are off. Switching them on downloads a small helper (about 4 MB).";
        SwitchButton.Content = on ? "Switch off" : "Switch on";
        SwitchButton.IsEnabled = !_busy;
        AppsPanel.IsVisible = on;
        AppsPanel.IsEnabled = !_busy;
        AppsList.ItemsSource = _service.Entries.Select(entry => new AiAppRow(entry)).ToArray();

        IReadOnlyList<AiActivity> activity = _service.Store.Activity;
        ActivityPanel.IsVisible = activity.Count > 0;
        ActivityList.ItemsSource = activity
            .Select(a => new AiActivityRow($"{a.App}: {a.Text}", $"{a.At.ToLocalTime():d MMM yyyy, HH:mm}"))
            .ToArray();
    }

    private async void OnSwitch(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        ManualPanel.IsVisible = false;
        if (_service.Store.Enabled)
        {
            IReadOnlyList<string> left = await _service.DisableAsync().ConfigureAwait(true);
            return left.Count == 0
                ? null
                : $"Remove \"perfectdm\" yourself from the settings of {string.Join(", ", left)}. It no longer does anything.";
        }

        PackProgress.Value = 0;
        PackProgress.IsVisible = true;
        try
        {
            var progress = new Progress<double>(value => PackProgress.Value = value);
            await _service.EnableAsync(progress, _closing.Token).ConfigureAwait(true);
            return "Now connect the apps you use.";
        }
        finally
        {
            PackProgress.IsVisible = false;
        }
    }).ConfigureAwait(true);

    private async void OnConnectOrDisconnect(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AiAppRow { Entry: var entry })
        {
            return;
        }

        await RunAsync(async () =>
        {
            ManualPanel.IsVisible = false;
            if (entry.Connected is null)
            {
                await _service.ConnectAsync(entry.Connector!).ConfigureAwait(true);
                return $"{entry.Name} is connected. {entry.Connector!.AfterConnect}";
            }

            return await _service.DisconnectAsync(entry).ConfigureAwait(true)
                ? $"{entry.Name} is disconnected."
                : $"{entry.Name} is disconnected and can no longer use PDM. Remove \"perfectdm\" from its settings yourself.";
        }).ConfigureAwait(true);
    }

    private async void OnAlwaysAsk(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AiAppRow { Entry.Connected: { } app })
        {
            foreach (string folder in app.Folders)
            {
                await _service.Store.SetFolderAsync(app.Id, folder, allowed: false).ConfigureAwait(true);
            }
        }
    }

    private async void OnConnectOther(object? sender, RoutedEventArgs e)
    {
        string name = OtherName.Text?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            OtherName.Focus();
            return;
        }

        await RunAsync(async () =>
        {
            _manual = await _service.ConnectManuallyAsync(name).ConfigureAwait(true);
            ManualIntro.Text = $"Paste this into the MCP settings of {name}, or add its \"perfectdm\" part to the servers already there.";
            ManualJson.Text = _manual.Json;
            ManualPanel.IsVisible = true;
            OtherName.Text = string.Empty;
            return null;
        }).ConfigureAwait(true);
    }

    private async void OnCopyJson(object? sender, RoutedEventArgs e) => await CopyAsync(_manual?.Json).ConfigureAwait(true);

    private async void OnCopyCommand(object? sender, RoutedEventArgs e) =>
        await CopyAsync(_manual?.ClaudeCodeCommand).ConfigureAwait(true);

    private async Task CopyAsync(string? text)
    {
        if (text is not null && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
            ShowResult("Copied.");
        }
    }

    private async void OnClearActivity(object? sender, RoutedEventArgs e) =>
        await _service.Store.ClearActivityAsync().ConfigureAwait(true);

    /// <summary>Runs one change at a time and shows what came of it.</summary>
    private async Task RunAsync(Func<Task<string?>> change)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        ShowResult(null);
        Refresh();
        string? result = null;
        try
        {
            result = await change().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is AiPackException or AiAppConnectException)
        {
            result = ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            _busy = false;
            Refresh();
            ShowResult(result);
        }
    }

    private void ShowResult(string? text)
    {
        ResultText.Text = text;
        ResultText.IsVisible = text is not null;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
