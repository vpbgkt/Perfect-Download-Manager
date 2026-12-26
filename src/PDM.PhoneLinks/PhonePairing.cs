using System.Collections;
using System.Security.Cryptography;
using QRCoder;

namespace PDM.PhoneLinks;

/// <summary>One QR code on the screen. It works for one phone and for a few minutes.</summary>
public sealed class PhonePairing : IDisposable
{
    /// <summary>How long a code can be scanned. The relay enforces the same limit.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _box;
    private readonly string _secret = PhoneLinkCrypto.NewSecret(16);

    internal PhonePairing(Uri site, string box, DateTimeOffset now)
    {
        _box = box;
        ExpiresAt = now + Lifetime;

        // Everything after the # stays in the phone's browser: it is never sent to a server.
        Address = new Uri(site, $"/send/#p1.{box}.{Id}.{_secret}.{PhoneLinkCrypto.ExportPublicKey(_key)}");
    }

    internal string Id { get; } = PhoneLinkCrypto.NewId();

    /// <summary>What the QR code says: the phone page's address with the pairing data.</summary>
    public Uri Address { get; }

    /// <summary>When the code stops working.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The QR code as rows of dark (true) and light modules, with its light border.</summary>
    public IReadOnlyList<IReadOnlyList<bool>> CreateQrCode()
    {
        // A code on a screen is never dirty or torn, so the lowest error correction keeps the modules big.
        using QRCodeData data = QRCodeGenerator.GenerateQrCode(Address.AbsoluteUri, QRCodeGenerator.ECCLevel.L);
        return data.ModuleMatrix.Select(row => (IReadOnlyList<bool>)row.Cast<bool>().ToArray()).ToArray();
    }

    internal PhoneKeys DeriveKeys(string phoneKey) => PhoneLinkCrypto.DeriveKeys(_key, _box, Id, _secret, phoneKey);

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();
}
