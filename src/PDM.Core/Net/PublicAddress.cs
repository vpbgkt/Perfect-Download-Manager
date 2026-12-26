using System.Net;
using System.Net.Sockets;

namespace PDM.Core.Net;

/// <summary>
/// Tells addresses on the public internet from this PC and the networks it is on. Used for links an AI app
/// supplies, which must not reach a router page or a program listening on this PC.
/// </summary>
public static class PublicAddress
{
    /// <summary>True when <paramref name="address"/> is on the public internet.</summary>
    /// <remarks>
    /// 198.18.0.0/15 counts as public although it is reserved: VPN and proxy tools that answer name lookups
    /// themselves use it as a stand-in for every public site.
    /// </remarks>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        byte[] b = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(b),
            AddressFamily.InterNetworkV6 => IsPublicV6(b),
            _ => false
        };
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> b) => b[0] switch
    {
        0 or 10 or 127 => false,
        100 => b[1] is < 64 or > 127,           // 100.64.0.0/10: provider and VPN networks
        169 => b[1] != 254,                      // link-local, including cloud metadata services
        172 => b[1] is < 16 or > 31,
        192 => b[1] != 168 && !(b[1] == 0 && b[2] == 0),
        >= 224 => false,                         // multicast, reserved, broadcast
        _ => true
    };

    private static bool IsPublicV6(ReadOnlySpan<byte> b)
    {
        // Addresses that carry an IPv4 address are as public as that address.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
        {
            return b[4..12].IndexOfAnyExcept((byte)0) < 0 && IsPublicV4(b[12..16]); // 64:ff9b::/96
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4(b[2..6]); // 2002::/16
        }

        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0)
        {
            return false; // Teredo
        }

        return (b[0] & 0xe0) == 0x20; // 2000::/3 is the only range given out for the public internet
    }
}
