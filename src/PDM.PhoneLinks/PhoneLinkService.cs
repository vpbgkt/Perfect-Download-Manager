using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PDM.Platform;

namespace PDM.PhoneLinks;

/// <summary>How the connection to the relay is doing.</summary>
public enum PhoneLinkConnection
{
    /// <summary>Not needed: no phone is paired.</summary>
    Off,

    /// <summary>Connecting, or trying again after losing the connection.</summary>
    Connecting,

    /// <summary>Links arrive at once.</summary>
    Connected
}

/// <summary>
/// Receives links from the user's paired phones. Connects to the relay only while at least one phone is
/// paired or a pairing code is on the screen; PDM contacts nothing for people who do not use this.
/// <para>
/// A link is stored (encrypted) before the relay is told to delete its copy, so a crash or a restart in
/// between loses nothing. The last <see cref="KeptLinks"/> stay as a history the user can go back to.
/// </para>
/// </summary>
public sealed class PhoneLinkService : IAsyncDisposable
{
    /// <summary>Where the relay and the phone page live.</summary>
    public static readonly Uri DefaultSite = new("https://perfectdownloadmanager.com/");

    private const string SecretName = "phone-links";
    private const int MaxUrlLength = 8000;
    private const int MaxNewLinks = 200;

    /// <summary>How many links the history holds. Links the user has not seen yet are kept beyond that.</summary>
    public const int KeptLinks = 10;

    // The relay deletes expired links by its own clock. This is a second check by the PC's clock, with
    // room for a phone or PC whose clock is a bit off.
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LongestExpiry = TimeSpan.FromDays(7);

    private readonly ISecretStore _secrets;
    private readonly ILogger _logger;
    private readonly Uri _site;
    private readonly Func<IRelayChannel> _createChannel;
    private readonly TimeProvider _time;
    private readonly string _pcName;
    private readonly SemaphoreSlim _gate = new(1, 1); // guards _state, _pairing and starting or stopping the connection
    private readonly CancellationTokenSource _disposing = new();

    private PhoneLinkState _state = new();
    private PhonePairing? _pairing;
    private IRelayChannel? _channel;
    private TaskCompletionSource _synced = NewSignal();
    private CancellationTokenSource? _connectionStop;
    private Task _connectionLoop = Task.CompletedTask;
    private volatile PhoneLinkConnection _connection;

    // Copies the UI can read at any time, replaced whenever _state is saved.
    private volatile IReadOnlyList<PairedPhone> _phones = [];
    private volatile IReadOnlyList<PhoneLink> _links = [];

    /// <param name="secrets">Encrypted storage for the paired phones' keys.</param>
    /// <param name="logger">Diagnostics. Links are never logged, only their number.</param>
    /// <param name="proxy">The proxy from PDM's settings, or null for the system's.</param>
    /// <param name="site">Where the relay is; the default is PDM's own.</param>
    public PhoneLinkService(ISecretStore secrets, ILogger logger, IWebProxy? proxy = null, Uri? site = null)
        : this(secrets, logger, site ?? DefaultSite, () => new RelayChannel(site ?? DefaultSite, proxy), TimeProvider.System)
    {
    }

    internal PhoneLinkService(
        ISecretStore secrets, ILogger logger, Uri site, Func<IRelayChannel> createChannel, TimeProvider time)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _site = site;
        _createChannel = createChannel;
        _time = time;
        _pcName = Environment.MachineName;
    }

    /// <summary>How long the relay may take to answer; the tests shorten it.</summary>
    internal TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The code on the screen, for the tests that play the phone.</summary>
    internal PhonePairing? CurrentPairing => _pairing;

    /// <summary>The phones, links, pairing or connection changed. Raised on a background thread.</summary>
    public event Action? Changed;

    /// <summary>New links arrived together. Raised on a background thread; they are already in <see cref="Links"/>.</summary>
    public event Action<IReadOnlyList<PhoneLink>>? LinksArrived;

    /// <summary>A phone answered the code on the screen. Raised on a background thread.</summary>
    public event Action<PairedPhone>? PhonePaired;

    public PhoneLinkConnection Connection => _connection;

    public IReadOnlyList<PairedPhone> Phones => _phones;

    /// <summary>The last links, newest first.</summary>
    public IReadOnlyList<PhoneLink> Links => _links;

    /// <summary>Loads the paired phones and, when there are any, starts receiving in the background.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[]? saved = await _secrets.LoadAsync(SecretName, cancellationToken).ConfigureAwait(false);
            if (saved is not null)
            {
                try
                {
                    _state = JsonSerializer.Deserialize(saved, PhoneLinkJson.Default.PhoneLinkState) ?? new PhoneLinkState();
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "The paired phones could not be read; they need to be paired again.");
                }
            }

            UpdateCopies();
            UpdateConnection();
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Makes a new code for one phone and waits until it can be scanned. Replaces the code before it.
    /// </summary>
    /// <exception cref="IOException">The relay could not be reached.</exception>
    public async Task<PhonePairing> BeginPairingAsync(CancellationToken cancellationToken = default)
    {
        PhonePairing pairing;
        Task ready;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? replaced = _pairing?.Id;
            _pairing?.Dispose();
            pairing = _pairing = new PhonePairing(_site, PhoneLinkCrypto.BoxFor(_state.Token), _time.GetUtcNow());
            if (_connection == PhoneLinkConnection.Connected && _channel is { } channel)
            {
                _synced = NewSignal();
                if (replaced is not null)
                {
                    await TrySendAsync(channel, new RelayMessage { Type = "pair-close", Id = replaced }).ConfigureAwait(false);
                }

                await TrySyncAsync(channel).ConfigureAwait(false);
            }
            else
            {
                StopConnection(); // it may be waiting minutes for its next try; the user is waiting now
            }

            UpdateConnection();
            ready = _synced.Task;
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await ready.WaitAsync(AnswerTimeout, cancellationToken).ConfigureAwait(false);
            return pairing;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await EndPairingAsync(pairing).ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new IOException("PDM could not reach its server. Check your internet connection and try again.", ex);
        }
    }

    /// <summary>Makes the code useless: its window was closed, or its time is up.</summary>
    public async Task EndPairingAsync(PhonePairing pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_pairing, pairing))
            {
                return; // used, or replaced by a newer code
            }

            _pairing = null;
            pairing.Dispose();
            if (_channel is { } channel)
            {
                await TrySendAsync(channel, new RelayMessage { Type = "pair-close", Id = pairing.Id }).ConfigureAwait(false);
                await TrySyncAsync(channel).ConfigureAwait(false);
            }

            UpdateConnection();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Locks the phone out. Its key is deleted here at once, so nothing more from it can be read even if the
    /// relay only hears of it later.
    /// </summary>
    public async Task RemovePhoneAsync(string phoneId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state.Phones.RemoveAll(p => p.Id == phoneId) == 0)
            {
                return;
            }

            _state.RemovalPending = true;
            await SaveAsync().ConfigureAwait(false);
            if (_channel is { } channel)
            {
                await TrySyncAsync(channel).ConfigureAwait(false);
            }

            UpdateConnection();
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>Notes that the user opened or downloaded a link.</summary>
    public Task MarkOpenedAsync(string linkId) =>
        ChangeLinksAsync(l => l.Id == linkId, l => l with { IsNew = false, Opened = _time.GetUtcNow() });

    /// <summary>Notes that the user has seen these links, whether they opened them or not.</summary>
    public Task MarkSeenAsync(IReadOnlySet<string> linkIds) =>
        ChangeLinksAsync(l => l.IsNew && linkIds.Contains(l.Id), l => l with { IsNew = false });

    /// <summary>Takes a link out of the list.</summary>
    public Task RemoveLinkAsync(string linkId) => ChangeLinksAsync(l => l.Id == linkId, _ => null);

    /// <summary>Empties the list.</summary>
    public Task ClearLinksAsync() => ChangeLinksAsync(_ => true, _ => null);

    /// <summary>Changes the links that match, or removes those for which <paramref name="change"/> returns null.</summary>
    private async Task ChangeLinksAsync(Predicate<StoredLink> match, Func<StoredLink, StoredLink?> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_state.Links.Exists(match))
            {
                return;
            }

            _state.Links = _state.Links.Select(l => match(l) ? change(l) : l).OfType<StoredLink>().ToList();

            await SaveAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
    }

    // ---- Connection ------------------------------------------------------------------------------

    /// <summary>Starts or stops the connection loop to match what is needed. Call with the gate held.</summary>
    private void UpdateConnection()
    {
        bool needed = (_state.Phones.Count > 0 || _state.RemovalPending || _pairing is not null) && !_disposing.IsCancellationRequested;
        if (needed && _connectionStop is null)
        {
            _connectionStop = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token);
            _synced = NewSignal();
            CancellationToken stop = _connectionStop.Token;
            Task previous = _connectionLoop;
            _connectionLoop = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await RunConnectionAsync(stop).ConfigureAwait(false);
            }, CancellationToken.None);
        }
        else if (!needed)
        {
            StopConnection();
        }
    }

    private void StopConnection()
    {
        _connectionStop?.Cancel();
        _connectionStop?.Dispose();
        _connectionStop = null;
    }

    private async Task RunConnectionAsync(CancellationToken stop)
    {
        int failures = 0;
        while (!stop.IsCancellationRequested)
        {
            SetConnection(PhoneLinkConnection.Connecting);
            try
            {
                await using IRelayChannel channel = _createChannel();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    timeout.CancelAfter(AnswerTimeout);
                    await channel.ConnectAsync(PhoneLinkCrypto.BoxFor(_state.Token), _state.Token, timeout.Token).ConfigureAwait(false);
                }

                await _gate.WaitAsync(stop).ConfigureAwait(false);
                try
                {
                    _channel = channel;
                    await TrySyncAsync(channel).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }

                while (await channel.ReceiveAsync(stop).ConfigureAwait(false) is { } message)
                {
                    failures = 0;
                    await HandleAsync(channel, message).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or HttpRequestException)
            {
                _logger.LogDebug(ex, "The connection for links from the phone was lost.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while receiving links from the phone.");
            }
            finally
            {
                _channel = null;
            }

            // 2 s, 4 s, 8 s ... up to 5 minutes, each a little different, so PCs that lost the relay
            // together do not all come back in the same second.
            failures++;
            double seconds = Math.Min(300, Math.Pow(2, Math.Min(failures, 9))) * (0.75 + Random.Shared.NextDouble() / 2);
            SetConnection(PhoneLinkConnection.Connecting);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), _time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetConnection(PhoneLinkConnection.Off);
    }

    private void SetConnection(PhoneLinkConnection value)
    {
        if (_connection != value)
        {
            _connection = value;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Tells the relay about the open code and the full list of phones. It answers with the waiting links,
    /// which also shows it has handled both. Call with the gate held.
    /// </summary>
    private async Task TrySyncAsync(IRelayChannel channel)
    {
        if (_pairing is { } pairing)
        {
            await TrySendAsync(channel, new RelayMessage { Type = "pair-open", Id = pairing.Id }).ConfigureAwait(false);
        }

        await TrySendAsync(channel, new RelayMessage
        {
            Type = "phones",
            Phones = _state.Phones.Select(p => new RelayPhone(p.Id, p.TokenHash)).ToArray()
        }).ConfigureAwait(false);
    }

    private async Task TrySendAsync(IRelayChannel channel, RelayMessage message)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token);
        timeout.CancelAfter(AnswerTimeout);
        try
        {
            await channel.SendAsync(JsonSerializer.Serialize(message, PhoneLinkJson.Default.RelayMessage), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException
                                       or InvalidOperationException)
        {
            // The receive loop notices the same loss and reconnects, which sends everything again.
            _logger.LogDebug(ex, "Could not send {Type} to the relay.", message.Type);
        }
    }

    // ---- Messages --------------------------------------------------------------------------------

    private async Task HandleAsync(IRelayChannel channel, string json)
    {
        RelayMessage? message;
        try
        {
            message = JsonSerializer.Deserialize(json, PhoneLinkJson.Default.RelayMessage);
        }
        catch (JsonException)
        {
            return;
        }

        switch (message)
        {
            case { Type: "links", Links: { } links }:
                _synced.TrySetResult();
                SetConnection(PhoneLinkConnection.Connected);
                await NoteSyncedAsync().ConfigureAwait(false);
                await ReceiveLinksAsync(channel, links).ConfigureAwait(false);
                break;

            case { Type: "pair", Id: { } id, Key: { } key, Data: { } data }:
                await AcceptPhoneAsync(channel, id, key, data).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>The relay has the current list of phones, so a removed one is locked out there too.</summary>
    private async Task NoteSyncedAsync()
    {
        if (!_state.RemovalPending)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _state.RemovalPending = false;
            await SaveAsync().ConfigureAwait(false);
            UpdateConnection();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task AcceptPhoneAsync(IRelayChannel channel, string id, string phoneKey, string data)
    {
        StoredPhone phone;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pairing is not { } pairing || pairing.Id != id || pairing.ExpiresAt < _time.GetUtcNow())
            {
                return;
            }

            // One answer per code, right or wrong.
            _pairing = null;
            using (pairing)
            {
                string box = PhoneLinkCrypto.BoxFor(_state.Token);
                PhoneKeys keys;
                PhoneHello? hello;
                try
                {
                    // Opening it proves the phone saw this screen: the relay does not know the code's secret.
                    keys = pairing.DeriveKeys(phoneKey);
                    hello = JsonSerializer.Deserialize(
                        PhoneLinkCrypto.Open(keys.LinkKey, ["pair", box, id], data), PhoneLinkJson.Default.PhoneHello);
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
                {
                    _logger.LogWarning(ex, "A phone's answer to the pairing code could not be verified; ignored.");
                    await TrySendAsync(channel, new RelayMessage { Type = "pair-close", Id = id }).ConfigureAwait(false);
                    UpdateConnection();
                    return;
                }

                phone = new StoredPhone(id, CleanName(hello?.Name), Convert.ToBase64String(keys.LinkKey),
                    PhoneLinkCrypto.Hash(keys.Token), _time.GetUtcNow());
                _state.Phones.RemoveAll(p => p.Id == hello?.Replaces);
                _state.Phones.Add(phone);
                await SaveAsync().ConfigureAwait(false);

                byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new PcHello(_pcName), PhoneLinkJson.Default.PcHello);
                await TrySendAsync(channel, new RelayMessage
                {
                    Type = "pair-done",
                    Id = id,
                    TokenHash = phone.TokenHash,
                    Reply = PhoneLinkCrypto.Seal(keys.ReplyKey, ["reply", box, id], reply)
                }).ConfigureAwait(false);
                if (hello?.Replaces is not null)
                {
                    await TrySyncAsync(channel).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Paired a phone for sending links.");
        PhonePaired?.Invoke(ToPhone(phone));
        Changed?.Invoke();
    }

    private async Task ReceiveLinksAsync(IRelayChannel channel, RelayLink[] incoming)
    {
        if (incoming.Length == 0)
        {
            return;
        }

        var arrived = new List<PhoneLink>();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            _state.Seen.RemoveAll(s => s.Until < now);
            foreach (RelayLink link in incoming)
            {
                if (_state.Seen.Any(s => s.Id == link.Id) || Read(link, now) is not { } stored)
                {
                    continue;
                }

                _state.Seen.Add(new SeenLink(link.Id, now + LongestExpiry + ClockSlack));
                _state.Links.Add(stored);
                arrived.Add(ToLink(stored));

                int phone = _state.Phones.FindIndex(p => p.Id == link.Phone);
                _state.Phones[phone] = _state.Phones[phone] with { LastLink = now };
            }

            int tooMany = _state.Links.Count - KeptLinks;
            _state.Links.RemoveAll(l => !l.IsNew && tooMany-- > 0); // the oldest come first
            if (_state.Links.Count > MaxNewLinks)
            {
                _state.Links.RemoveRange(0, _state.Links.Count - MaxNewLinks);
            }

            if (arrived.Count > 0)
            {
                await SaveAsync().ConfigureAwait(false);
            }

            // Only now, with the links safely stored, may the relay delete them. Links that cannot be read
            // are included: they never will be.
            await TrySendAsync(channel, new RelayMessage { Type = "ack", Ids = incoming.Select(l => l.Id).ToArray() })
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (arrived.Count > 0)
        {
            _logger.LogInformation("Received {Count} link(s) from a phone.", arrived.Count);
            LinksArrived?.Invoke(arrived);
            Changed?.Invoke();
        }
    }

    private StoredLink? Read(RelayLink link, DateTimeOffset now)
    {
        if (_state.Phones.Find(p => p.Id == link.Phone) is not { } phone)
        {
            return null;
        }

        try
        {
            byte[] plain = PhoneLinkCrypto.Open(Convert.FromBase64String(phone.LinkKey),
                ["link", PhoneLinkCrypto.BoxFor(_state.Token), phone.Id, link.Id], link.Data);
            LinkContent? content = JsonSerializer.Deserialize(plain, PhoneLinkJson.Default.LinkContent);
            if (content?.Url is not { Length: <= MaxUrlLength } url || !IsWebLink(url) ||
                DateTimeOffset.FromUnixTimeMilliseconds(content.Expires) + ClockSlack < now)
            {
                _logger.LogInformation("Ignored something from a phone that was not a web link, or had expired.");
                return null;
            }

            return new StoredLink(link.Id, url, phone.Name, DateTimeOffset.FromUnixTimeMilliseconds(content.Sent));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            _logger.LogWarning(ex, "A link from a phone could not be decrypted; ignored.");
            return null;
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    /// <summary>Only web links: a file: or program link from outside could run something on this PC.</summary>
    private static bool IsWebLink(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string CleanName(string? name)
    {
        string clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        return clean.Length > 0 ? clean : "Phone";
    }

    /// <summary>Call with the gate held.</summary>
    private Task SaveAsync()
    {
        UpdateCopies();
        return _secrets.SaveAsync(SecretName,
            JsonSerializer.SerializeToUtf8Bytes(_state, PhoneLinkJson.Default.PhoneLinkState));
    }

    private void UpdateCopies()
    {
        _phones = _state.Phones.Select(ToPhone).ToArray();
        _links = _state.Links.Select(ToLink).Reverse().ToArray();
    }

    private static PairedPhone ToPhone(StoredPhone p) => new(p.Id, p.Name, p.Added, p.LastLink);

    private static PhoneLink ToLink(StoredLink l) => new(l.Id, new Uri(l.Url), l.PhoneName, l.Sent, l.IsNew, l.Opened);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposing.IsCancellationRequested)
        {
            return;
        }

        await _disposing.CancelAsync().ConfigureAwait(false);
        await _connectionLoop.ConfigureAwait(false);
        _pairing?.Dispose();
        _connectionStop?.Dispose();
    }
}
