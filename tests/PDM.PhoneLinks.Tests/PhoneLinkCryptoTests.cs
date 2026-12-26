using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PDM.PhoneLinks.Tests;

/// <summary>PDM and the phone page derive the same keys and read each other's messages.</summary>
public sealed class PhoneLinkCryptoTests
{
    private static readonly JsonElement Vector = JsonDocument.Parse(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "protocol-vector.json"))).RootElement;

    private static string Get(string name) => Vector.GetProperty(name).GetString()!;

    private static PhoneKeys KeysFromVector()
    {
        byte[] point = Base64Url.DecodeFromChars(Get("pcKey"));
        using var pc = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Base64Url.DecodeFromChars(Get("pcPrivate")),
            Q = new ECPoint { X = point[1..33], Y = point[33..] }
        });
        Assert.Equal(Get("pcKey"), PhoneLinkCrypto.ExportPublicKey(pc));
        return PhoneLinkCrypto.DeriveKeys(pc, Get("box"), Get("id"), Get("secret"), Get("phoneKey"));
    }

    [Fact]
    public void Reads_what_the_phone_page_encrypted()
    {
        PhoneKeys keys = KeysFromVector();

        Assert.Equal(Get("token"), keys.Token);
        byte[] link = PhoneLinkCrypto.Open(keys.LinkKey, ["link", Get("box"), Get("id"), Get("linkId")], Get("link"));
        Assert.Equal("https://example.com/ünï?a=1&b=2", JsonDocument.Parse(link).RootElement.GetProperty("url").GetString());
        byte[] reply = PhoneLinkCrypto.Open(keys.ReplyKey, ["reply", Get("box"), Get("id")], Get("reply"));
        Assert.Contains("PC", Encoding.UTF8.GetString(reply));
    }

    [Fact]
    public void Refuses_a_message_that_was_changed_moved_or_made_with_another_key()
    {
        PhoneKeys keys = KeysFromVector();
        string[] context = ["link", Get("box"), Get("id"), Get("linkId")];
        string data = Get("link");
        string changed = data[..20] + (data[20] == 'A' ? 'B' : 'A') + data[21..];

        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.Open(keys.LinkKey, context, changed));
        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.Open(keys.LinkKey, [.. context[..3], "other"], data));
        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.Open(keys.ReplyKey, context, data));
        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.Open(keys.LinkKey, context, "AAAA"));
    }

    [Fact]
    public void Refuses_a_phone_key_that_is_not_on_the_curve()
    {
        using var pc = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        string invalid = Base64Url.EncodeToString([4, .. Enumerable.Repeat((byte)1, 64)]);

        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.DeriveKeys(pc, "box", "id", "AAAA", invalid));
        Assert.ThrowsAny<CryptographicException>(() => PhoneLinkCrypto.DeriveKeys(pc, "box", "id", "AAAA", "AAAA"));
    }
}
