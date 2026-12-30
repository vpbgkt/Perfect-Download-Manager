using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PDM.App.AiApps;

namespace PDM.App.Avalonia.Views;

/// <summary>One app in the list.</summary>
public sealed record AiAppRow(AiAppEntry Entry)
{
    public bool IsConnected => Entry.Connected is not null;

    public string Name => Entry.Name;
    public string ButtonText => IsConnected ? "Disconnect" : "Connect";

    public string Detail => Entry.Connected switch
    {
        null => "Not connected",
        { Folders.Count: 0 } => "Connected. PDM asks before every download.",
        _ => "Connected. PDM asks, except for files saved in:"
    };

    /// <summary>Where this app may save without asking.</summary>
    public IReadOnlyList<AiFolderRow> Folders { get; } =
        Entry.Connected?.Folders.Select(folder => new AiFolderRow(Entry.Id, Entry.Name, folder)).ToArray() ?? [];

    /// <summary>What a screen reader says for the row's buttons.</summary>
    public string ButtonLabel => $"{ButtonText} {Name}";
    public string AllowLabel => $"Allow a folder for {Name}";
}

/// <summary>A folder one app may save in without asking.</summary>
public sealed record AiFolderRow(string AppId, string AppName, string Folder)
{
    /// <summary>What a screen reader says for the row's button.</summary>
    public string RemoveLabel => $"Ask again when {AppName} saves in {Folder}";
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
        StateText.Text = _busy ? "One moment..." : on ? "AI apps are on" : "AI apps are off";
        StateDetail.Text = on ? "Apps you connect below can ask PDM to download." : "Switching them on downloads a small helper (about 4 MB).";
        StateTile.Classes.Set("success", on);
        StateTile.Classes.Set("neutral", !on);
        SwitchButton.Content = on ? "Switch off" : "Switch on";
        SwitchButton.Classes.Set("brand", !on);
        SwitchButton.Classes.Set("outline", on);
        SwitchButton.IsEnabled = !_busy;
        AppsPanel.IsVisible = on;
        AppsPanel.IsEnabled = !_busy;
        AiAppRow[] rows = _service.Entries.Select(entry => new AiAppRow(entry)).ToArray();
        AppsList.ItemsSource = rows;
        FolderTip.IsVisible = rows.Any(row => row.IsConnected);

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

    private async void OnAllowFolder(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AiAppRow { Entry: var entry })
        {
            return;
        }

        IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Choose where {entry.Name} may save without asking",
            AllowMultiple = false
        }).ConfigureAwait(true);

        // "This PC" and other places without a path on disk have none.
        if (picked.Count > 0)
        {
            await AllowFolderAsync(entry, picked[0].TryGetLocalPath() ?? string.Empty).ConfigureAwait(true);
        }
    }

    /// <summary>Allows the folder the user picked, or says why PDM will keep asking about it.</summary>
    internal Task AllowFolderAsync(AiAppEntry entry, string folder) => RunAsync(async () =>
        await _service.AllowFolderAsync(entry.Id, folder).ConfigureAwait(true)
            ? $"{entry.Name} can now save in {folder} without asking. PDM still asks about programs."
            : "PDM cannot allow that folder. Choose an ordinary folder on this PC, not one of Windows or a hidden one.");

    private async void OnRemoveFolder(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AiFolderRow row)
        {
            await _service.Store.SetFolderAsync(row.AppId, row.Folder, allowed: false).ConfigureAwait(true);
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
            Dispatcher.UIThread.Post(ManualPanel.BringIntoView, DispatcherPriority.Background); // once it has a size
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
