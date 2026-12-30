using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PDM.Core.Models;
using PDM.Core.Persistence;
using PDM.PhoneLinks;

namespace PDM.App.Avalonia.Views;

/// <summary>One paired phone in the list.</summary>
public sealed record PhoneRow(string Id, string Name, string Detail)
{
    /// <summary>What a screen reader says for the row's button.</summary>
    public string RemoveLabel => $"Remove {Name}";
}

/// <summary>Shows the last links from the user's phones, pairs a phone with this PC, and lists the paired phones.</summary>
public partial class PhoneLinksWindow : Window
{
    private readonly PhoneLinkService _service = null!;
    private readonly AppSettings _settings = new();
    private readonly JsonSettingsStore? _store;
    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _closing = new();
    private PhonePairing? _pairing;

    public PhoneLinksWindow()
    {
        InitializeComponent();
    }

    /// <param name="service">Holds the links and the phones.</param>
    /// <param name="settings">PDM's settings.</param>
    /// <param name="store">Where they are saved.</param>
    /// <param name="open">Opens one link in the browser or in PDM.</param>
    public PhoneLinksWindow(
        PhoneLinkService service, AppSettings settings, JsonSettingsStore store, Func<PhoneLink, Task> open) : this()
    {
        _service = service;
        _settings = settings;
        _store = store;

        KeepRunningBox.IsChecked = settings.KeepRunning;
        KeepRunningBox.IsCheckedChanged += OnOptionChanged;

        _countdown.Tick += (_, _) => UpdateCountdown();
        _service.Changed += OnServiceChanged;
        _service.PhonePaired += OnPhonePaired;
        Links.Follow(service, open);
        Refresh();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _countdown.Stop();
        _closing.Cancel();
        if (_store is null)
        {
            return;
        }

        _service.Changed -= OnServiceChanged;
        _service.PhonePaired -= OnPhonePaired;

        // A code nobody can see any more must not stay usable.
        EndPairing();
    }

    private void OnServiceChanged() => Dispatcher.UIThread.Post(Refresh);

    private void OnPhonePaired(PairedPhone phone) => Dispatcher.UIThread.Post(() =>
    {
        _pairing = null;
        ShowPairingText($"{phone.Name} is paired. Share a link to PDM on your phone to try it.");
        PairButton.Content = "Pair another phone";
    });

    private void Refresh()
    {
        IReadOnlyList<PairedPhone> phones = _service.Phones;
        PhonesList.ItemsSource = phones
            .Select(p => new PhoneRow(p.Id, p.Name, p.LastLink is { } last
                ? $"Last link {last.ToLocalTime():d MMM yyyy, HH:mm}"
                : $"Paired {p.Added.ToLocalTime():d MMM yyyy}"))
            .ToArray();

        bool connected = _service.Connection == PhoneLinkConnection.Connected;
        ConnectionText.Text = connected ? "Connected" : "Connecting...";
        ConnectionBadge.IsVisible = phones.Count > 0;
        ConnectionBadge.Classes.Set("success", connected);
        ConnectionBadge.Classes.Set("warning", !connected);

        // Pairing is the next step only while there is no phone.
        PairButton.Classes.Set("brand", phones.Count == 0);
        PairButton.Classes.Set("outline", phones.Count > 0);
        if (phones.Count == 0 && string.IsNullOrEmpty(PairingText.Text))
        {
            PairingText.Text = "No phone yet. Pair one once, then share links from any app on it.";
        }

        PairingText.IsVisible = !CodePanel.IsVisible && !string.IsNullOrEmpty(PairingText.Text);
        LinksPanel.IsVisible = _service.Links.Count > 0 && !CodePanel.IsVisible;
    }

    private async void OnPair(object? sender, RoutedEventArgs e)
    {
        PairButton.IsEnabled = false;
        ShowPairingText("Getting a code...");
        try
        {
            PhonePairing pairing = await _service.BeginPairingAsync(_closing.Token).ConfigureAwait(true);
            _pairing = pairing;
            Code.Code = pairing.CreateQrCode();
            CodePanel.IsVisible = true;
            PairButton.Content = "New code";
            Refresh();
            UpdateCountdown();
            _countdown.Start();
        }
        catch (IOException ex)
        {
            ShowPairingText(ex.Message);
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            PairButton.IsEnabled = true;
        }
    }

    private void UpdateCountdown()
    {
        if (_pairing is not { } pairing)
        {
            _countdown.Stop();
            return;
        }

        TimeSpan left = pairing.ExpiresAt - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            EndPairing();
            ShowPairingText("The code has expired. Choose New code to try again.");
            return;
        }

        CountdownText.Text = $"Works once, for {left:m\\:ss} more";
    }

    /// <summary>Shows a message in place of the code.</summary>
    private void ShowPairingText(string text)
    {
        _countdown.Stop();
        CodePanel.IsVisible = false;
        Code.Code = null;
        PairingText.Text = text;
        Refresh();
    }

    private void EndPairing()
    {
        if (_pairing is { } pairing)
        {
            _pairing = null;
            _ = _service.EndPairingAsync(pairing);
        }
    }

    private async void OnRemovePhone(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is PhoneRow phone &&
            await ConfirmDialog.ShowAsync(this, "Remove phone",
                $"Remove {phone.Name}? It can no longer send links to this PC.").ConfigureAwait(true))
        {
            await _service.RemovePhoneAsync(phone.Id).ConfigureAwait(true);
            PairingText.Text = null; // it may still say that this phone is paired
            Refresh();
        }
    }

    private void OnClearLinks(object? sender, RoutedEventArgs e) => _ = _service.ClearLinksAsync();

    private async void OnOptionChanged(object? sender, RoutedEventArgs e)
    {
        _settings.KeepRunning = KeepRunningBox.IsChecked == true;
        (Application.Current as App)?.RefreshKeepRunning();
        try
        {
            await _store!.SaveAsync(_settings).ConfigureAwait(true);
        }
        catch (IOException)
        {
            // In effect until PDM closes; the next change saves it again.
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
