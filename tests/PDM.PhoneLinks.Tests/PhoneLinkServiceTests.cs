using Microsoft.Extensions.Logging.Abstractions;

namespace PDM.PhoneLinks.Tests;

/// <summary>Pairing, receiving and removing, with a stand-in for the relay and for the phone.</summary>
public sealed class PhoneLinkServiceTests : IAsyncLifetime
{
    private readonly MemorySecrets _secrets = new();
    private readonly FakeRelay _relay = new();
    private PhoneLinkService _service = null!;

    public Task InitializeAsync() => StartServiceAsync();

    public async Task DisposeAsync() => await _service.DisposeAsync();

    private async Task StartServiceAsync()
    {
        _service = new PhoneLinkService(_secrets, NullLogger.Instance, new Uri("https://relay.test/"),
            () => new FakeChannel(_relay), TimeProvider.System) { AnswerTimeout = TimeSpan.FromSeconds(3) };
        await _service.StartAsync();
    }

    [Fact]
    public async Task Contacts_nothing_until_a_phone_is_paired()
    {
        await Task.Delay(100);

        Assert.Equal(0, _relay.Connections);
        Assert.Equal(PhoneLinkConnection.Off, _service.Connection);
    }

    [Fact]
    public async Task Pairs_a_phone_that_scanned_the_code_and_tells_it_the_pc_name()
    {
        var paired = new TaskCompletionSource<PairedPhone>();
        _service.PhonePaired += paired.SetResult;

        FakePhone phone = await PairAsync("Pixel 9");

        Assert.Equal("Pixel 9", (await paired.Task.WaitAsync(Soon)).Name);
        Assert.Equal(Environment.MachineName, phone.PcName);
        Assert.Equal("Pixel 9", Assert.Single(_service.Phones).Name);
    }

    [Fact]
    public async Task Code_is_an_address_on_the_site_with_the_secret_after_the_hash()
    {
        PhonePairing pairing = await _service.BeginPairingAsync();

        Assert.StartsWith("https://relay.test/send/#p1.", pairing.Address.AbsoluteUri);
        IReadOnlyList<IReadOnlyList<bool>> qr = pairing.CreateQrCode();
        Assert.All(qr, row => Assert.Equal(qr.Count, row.Count));
        Assert.InRange(qr.Count, 21 + 8, 69 + 8); // stays easy to scan from a screen
        await _service.EndPairingAsync(pairing);
    }

    [Fact]
    public async Task An_answer_from_someone_who_did_not_see_the_code_is_refused()
    {
        PhonePairing pairing = await _service.BeginPairingAsync();
        string address = pairing.Address.Fragment;
        // The relay knows the box and the id, but not the secret.
        string[] parts = address.Split('.');
        parts[3] = PhoneLinkCrypto.NewSecret(16);
        var stranger = new FakePhone(string.Join('.', parts));

        _relay.Push(stranger.Answer("Stranger"));
        await _relay.WaitForAsync("pair-close");

        Assert.Empty(_service.Phones);
    }

    [Fact]
    public async Task A_code_works_once()
    {
        PhonePairing pairing = await _service.BeginPairingAsync();
        string fragment = pairing.Address.Fragment;
        var first = new FakePhone(fragment);
        _relay.Push(first.Answer("First"));
        await _relay.WaitForAsync("pair-done");

        _relay.Push(new FakePhone(fragment).Answer("Second"));
        _relay.Push("{\"type\":\"links\",\"links\":[]}");
        await Task.Delay(100);

        Assert.Equal("First", Assert.Single(_service.Phones).Name);
    }

    [Fact]
    public async Task Receives_a_link_stores_it_and_only_then_confirms_it()
    {
        FakePhone phone = await PairAsync();
        bool storedBeforeAck = false;
        _relay.OnMessage = m => storedBeforeAck |= m.Type == "ack" && _secrets.Saves > 1 && _service.Links.Count == 1;
        Task<IReadOnlyList<PhoneLink>> arrived = NextLinksAsync();

        _relay.PushLinks(phone.Link("https://example.com/page", "link-1"));

        PhoneLink link = Assert.Single(await arrived);
        Assert.Equal("https://example.com/page", link.Url.AbsoluteUri);
        Assert.Equal(["link-1"], (await _relay.WaitForAsync("ack")).Ids!);
        Assert.True(storedBeforeAck);
        Assert.NotNull(Assert.Single(_service.Phones).LastLink);

        await _service.RemoveLinkAsync("link-1");
        Assert.Empty(_service.Links);
    }

    [Fact]
    public async Task The_same_link_sent_again_by_the_relay_is_shown_once()
    {
        FakePhone phone = await PairAsync();
        RelayLink link = phone.Link("https://example.com/", "link-1");
        _relay.PushLinks(link);
        await _relay.WaitForAsync("ack");
        await _service.RemoveLinkAsync("link-1");

        _relay.PushLinks(link);
        await _relay.WaitForAsync("ack");

        Assert.Empty(_service.Links);
    }

    [Fact]
    public async Task The_last_ten_links_are_kept_with_what_the_user_did()
    {
        FakePhone phone = await PairAsync();
        async Task ReceiveAsync(int from, int count)
        {
            _relay.PushLinks(Enumerable.Range(from, count)
                .Select(i => phone.Link($"https://example.com/{i}", $"link-{i}")).ToArray());
            await _relay.WaitForAsync("ack");
        }

        await ReceiveAsync(1, 12);
        Assert.Equal(12, _service.Links.Count); // more than ten, but the user has not seen any yet
        Assert.Equal("link-12", _service.Links[0].Id);

        await _service.MarkOpenedAsync("link-12");
        await _service.MarkSeenAsync(_service.Links.Select(l => l.Id).ToHashSet());
        await ReceiveAsync(13, 1);
        await _service.DisposeAsync();
        await StartServiceAsync(); // and all of it is still known after a restart

        Assert.Equal(Enumerable.Range(4, 10).Reverse().Select(i => $"link-{i}"), _service.Links.Select(l => l.Id));
        Assert.Equal(["link-13"], _service.Links.Where(l => l.IsNew).Select(l => l.Id));
        Assert.Equal(["link-12"], _service.Links.Where(l => l.Opened is not null).Select(l => l.Id));

        await _service.ClearLinksAsync();
        Assert.Empty(_service.Links);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:privacy")]
    [InlineData(@"\\server\share\file.exe")]
    [InlineData("not a link")]
    public async Task Anything_but_a_web_link_is_dropped(string url)
    {
        FakePhone phone = await PairAsync();

        _relay.PushLinks(phone.Link(url, "link-1"));
        await _relay.WaitForAsync("ack"); // so the relay does not keep offering it

        Assert.Empty(_service.Links);
    }

    [Fact]
    public async Task An_expired_link_is_dropped_even_if_the_relay_delivers_it()
    {
        FakePhone phone = await PairAsync();

        _relay.PushLinks(phone.Link("https://example.com/", "link-1", expiresIn: TimeSpan.FromHours(-1)));
        await _relay.WaitForAsync("ack");

        Assert.Empty(_service.Links);
    }

    [Fact]
    public async Task Paired_phones_and_unopened_links_survive_a_restart()
    {
        FakePhone phone = await PairAsync();
        _relay.PushLinks(phone.Link("https://example.com/1", "link-1"));
        await _relay.WaitForAsync("ack");
        await _service.DisposeAsync();

        await StartServiceAsync();
        Assert.Equal("https://example.com/1", Assert.Single(_service.Links).Url.AbsoluteUri);
        Task<IReadOnlyList<PhoneLink>> arrived = NextLinksAsync();
        await _relay.WaitForAsync("phones");
        _relay.PushLinks(phone.Link("https://example.com/2", "link-2"));

        Assert.Equal("https://example.com/2", Assert.Single(await arrived).Url.AbsoluteUri);
    }

    [Fact]
    public async Task A_removed_phone_is_locked_out_here_and_at_the_relay()
    {
        FakePhone phone = await PairAsync();
        await _service.RemovePhoneAsync(phone.Id);

        RelayMessage sync = await _relay.WaitForAsync("phones");
        Assert.Empty(sync.Phones!);
        Assert.Empty(_service.Phones);

        // With no phone left, PDM stops contacting the relay.
        await WaitUntilAsync(() => _service.Connection == PhoneLinkConnection.Off);
    }

    [Fact]
    public async Task Pairing_the_same_phone_again_replaces_its_old_entry()
    {
        FakePhone old = await PairAsync("Pixel 9");
        await PairAsync("Pixel 9", replaces: old.Id);

        Assert.NotEqual(old.Id, Assert.Single(_service.Phones).Id);
    }

    [Fact]
    public async Task Pairing_without_a_connection_says_so()
    {
        _relay.Refuse = true;

        var error = await Assert.ThrowsAsync<IOException>(() => _service.BeginPairingAsync());

        Assert.Contains("internet connection", error.Message);
        await WaitUntilAsync(() => _service.Connection == PhoneLinkConnection.Off);
    }

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private async Task<FakePhone> PairAsync(string name = "Phone", string? replaces = null)
    {
        PhonePairing pairing = await _service.BeginPairingAsync();
        var phone = new FakePhone(pairing.Address.Fragment);
        _relay.Clear();
        _relay.Push(phone.Answer(name, replaces));
        phone.ReadReply(await _relay.WaitForAsync("pair-done"));
        await WaitUntilAsync(() => _service.Phones.Any(p => p.Id == phone.Id));
        return phone;
    }

    private Task<IReadOnlyList<PhoneLink>> NextLinksAsync()
    {
        var next = new TaskCompletionSource<IReadOnlyList<PhoneLink>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.LinksArrived += links => next.TrySetResult(links);
        return next.Task.WaitAsync(Soon);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }
}
