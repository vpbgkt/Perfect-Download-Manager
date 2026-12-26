using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using PDM.Platform;

namespace PDM.PhoneLinks.Tests;

// Stand-ins for the relay, the phone and the encrypted storage. Also compiled into PDM.App.Avalonia.Tests.

/// <summary>Does what website/send/protocol.js does, from the text of the QR code.</summary>
internal sealed class FakePhone
{
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _box;
    private readonly PhoneKeys _keys;

    public FakePhone(string fragment)
    {
        string[] parts = fragment.TrimStart('#').Split('.');
        (_box, Id) = (parts[1], parts[2]);
        byte[] pcKey = Base64Url.DecodeFromChars(parts[4]);
        using var pc = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = pcKey[1..33], Y = pcKey[33..] }
        });

        byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256,
            _key.DeriveRawSecretAgreement(pc.PublicKey), 32, Base64Url.DecodeFromChars(parts[3]),
            System.Text.Encoding.UTF8.GetBytes(
                $"pdm-send-v1|{purpose}|{_box}|{Id}|{parts[4]}|{PhoneLinkCrypto.ExportPublicKey(_key)}"));
        _keys = new PhoneKeys(Derive("link"), Derive("reply"), Base64Url.EncodeToString(Derive("token")));
    }

    public string Id { get; }

    public string? PcName { get; private set; }

    public string Answer(string name, string? replaces = null) => JsonSerializer.Serialize(new RelayMessage
    {
        Type = "pair",
        Id = Id,
        Key = PhoneLinkCrypto.ExportPublicKey(_key),
        Data = PhoneLinkCrypto.Seal(_keys.LinkKey, ["pair", _box, Id],
            JsonSerializer.SerializeToUtf8Bytes(new PhoneHello(name, replaces), PhoneLinkJson.Default.PhoneHello))
    }, PhoneLinkJson.Default.RelayMessage);

    public void ReadReply(RelayMessage done)
    {
        Xunit.Assert.Equal(PhoneLinkCrypto.Hash(_keys.Token), done.TokenHash);
        byte[] reply = PhoneLinkCrypto.Open(_keys.ReplyKey, ["reply", _box, Id], done.Reply!);
        PcName = JsonSerializer.Deserialize(reply, PhoneLinkJson.Default.PcHello)!.Name;
    }

    public RelayLink Link(string url, string id, TimeSpan? expiresIn = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var content = new LinkContent(url, now.ToUnixTimeMilliseconds(),
            (now + (expiresIn ?? TimeSpan.FromHours(1))).ToUnixTimeMilliseconds());
        return new RelayLink(id, Id, PhoneLinkCrypto.Seal(_keys.LinkKey, ["link", _box, Id, id],
            JsonSerializer.SerializeToUtf8Bytes(content, PhoneLinkJson.Default.LinkContent)));
    }
}

internal sealed class FakeRelay
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
    private readonly Channel<RelayMessage> _received = Channel.CreateUnbounded<RelayMessage>();

    public int Connections;
    public bool Refuse;
    public Action<RelayMessage>? OnMessage;
    public Channel<string> ToPc = Channel.CreateUnbounded<string>();

    public void Push(string message) => ToPc.Writer.TryWrite(message);

    public void PushLinks(params RelayLink[] links) => Push(JsonSerializer.Serialize(
        new RelayMessage { Type = "links", Links = links }, PhoneLinkJson.Default.RelayMessage));

    public void Receive(RelayMessage message)
    {
        OnMessage?.Invoke(message);
        _received.Writer.TryWrite(message);
        if (message.Type == "phones")
        {
            PushLinks();
        }
    }

    public void Clear()
    {
        while (_received.Reader.TryRead(out _))
        {
        }
    }

    public async Task<RelayMessage> WaitForAsync(string type)
    {
        using var timeout = new CancellationTokenSource(Soon);
        while (true)
        {
            RelayMessage message = await _received.Reader.ReadAsync(timeout.Token);
            if (message.Type == type)
            {
                return message;
            }
        }
    }
}

internal sealed class FakeChannel(FakeRelay relay) : IRelayChannel
{
    public Task ConnectAsync(string box, string token, CancellationToken cancellationToken)
    {
        Xunit.Assert.Equal(PhoneLinkCrypto.BoxFor(token), box);
        if (relay.Refuse)
        {
            throw new IOException("refused");
        }

        Interlocked.Increment(ref relay.Connections);
        relay.ToPc = Channel.CreateUnbounded<string>();
        return Task.CompletedTask;
    }

    public Task SendAsync(string message, CancellationToken cancellationToken)
    {
        relay.Receive(JsonSerializer.Deserialize(message, PhoneLinkJson.Default.RelayMessage)!);
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken) =>
        await relay.ToPc.Reader.ReadAsync(cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class MemorySecrets : ISecretStore
{
    private readonly ConcurrentDictionary<string, byte[]> _values = new();

    public int Saves;

    public Task<byte[]?> LoadAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_values.GetValueOrDefault(name));

    public Task SaveAsync(string name, byte[] data, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Saves);
        _values[name] = data;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_values.TryRemove(name, out _));
}
