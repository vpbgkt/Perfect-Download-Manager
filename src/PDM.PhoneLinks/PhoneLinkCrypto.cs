using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace PDM.PhoneLinks;

/// <summary>The keys one phone shares with this PC. The relay never sees any of them.</summary>
/// <param name="LinkKey">Decrypts what the phone sends.</param>
/// <param name="ReplyKey">Encrypts this PC's answer to the pairing.</param>
/// <param name="Token">What the phone shows the relay to be allowed to send.</param>
internal sealed record PhoneKeys(byte[] LinkKey, byte[] ReplyKey, string Token);

/// <summary>
/// The PC's half of the encryption in <c>website/send/protocol.js</c>, which explains the design. The two
/// must stay identical; <c>protocol-vector.json</c> in the tests is checked against both.
/// </summary>
internal static class PhoneLinkCrypto
{
    private const string Prefix = "pdm-send-v1";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int CoordinateSize = 32;

    public static string NewSecret(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>A link or pairing id: 96 random bits.</summary>
    public static string NewId() => NewSecret(12);

    /// <summary>The relay finds this PC by a hash of its token, so only the PC can open its own box.</summary>
    public static string BoxFor(string token) => Hash(token)[..22];

    public static string Hash(string text) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The public key as the 65 bytes Web Crypto uses: 4, X, Y.</summary>
    public static string ExportPublicKey(ECDiffieHellman key)
    {
        ECPoint q = key.ExportParameters(includePrivateParameters: false).Q;
        return Base64Url.EncodeToString([4, .. q.X!, .. q.Y!]);
    }

    /// <exception cref="CryptographicException">The phone's key is not a valid point on the curve.</exception>
    /// <exception cref="FormatException">The phone's key is not base64url.</exception>
    public static PhoneKeys DeriveKeys(
        ECDiffieHellman pcKey, string box, string pairingId, string secret, string phoneKey)
    {
        byte[] point = Base64Url.DecodeFromChars(phoneKey);
        if (point.Length != 1 + 2 * CoordinateSize || point[0] != 4)
        {
            throw new CryptographicException("Not an uncompressed P-256 public key.");
        }

        using ECDiffieHellman phone = Import(point);
        byte[] shared = pcKey.DeriveRawSecretAgreement(phone.PublicKey);
        byte[] salt = Base64Url.DecodeFromChars(secret);
        string pcPublic = ExportPublicKey(pcKey);

        byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeySize, salt,
            Encoding.UTF8.GetBytes(string.Join('|', Prefix, purpose, box, pairingId, pcPublic, phoneKey)));

        try
        {
            return new PhoneKeys(Derive("link"), Derive("reply"), Base64Url.EncodeToString(Derive("token")));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static ECDiffieHellman Import(byte[] point)
    {
        try
        {
            return ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..(1 + CoordinateSize)], Y = point[(1 + CoordinateSize)..] }
            });
        }
        catch (PlatformNotSupportedException ex)
        {
            // What Windows says about a point that is not on the curve.
            throw new CryptographicException("Not a valid P-256 public key.", ex);
        }
    }

    /// <param name="key">One of the phone's keys.</param>
    /// <param name="context">Ties the result to one box, phone and message, so it is useless anywhere else.</param>
    /// <param name="plain">What to encrypt.</param>
    public static string Seal(byte[] key, string[] context, ReadOnlySpan<byte> plain)
    {
        var output = new byte[NonceSize + plain.Length + TagSize];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length),
            AssociatedData(context));
        return Base64Url.EncodeToString(output);
    }

    /// <exception cref="CryptographicException">Changed on the way, or made with another key.</exception>
    /// <exception cref="FormatException">Not base64url.</exception>
    public static byte[] Open(byte[] key, string[] context, string data)
    {
        byte[] input = Base64Url.DecodeFromChars(data);
        if (input.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Too short.");
        }

        var plain = new byte[input.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize, plain.Length), input.AsSpan(^TagSize..), plain,
            AssociatedData(context));
        return plain;
    }

    private static byte[] AssociatedData(string[] context) =>
        Encoding.UTF8.GetBytes(Prefix + "|" + string.Join('|', context));
}
