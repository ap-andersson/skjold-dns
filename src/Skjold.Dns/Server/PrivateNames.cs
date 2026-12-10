using System.Net;
using System.Net.Sockets;

namespace Skjold.Dns.Server;

/// <summary>
/// Questions that only make sense inside your own network, and the upstreams that are inside it. Such questions
/// go only to upstreams on your network (a router knows its DHCP names); public resolvers would only learn your
/// addresses and names and answer "doesn't exist" anyway. Pi-hole calls this bogus-priv and domain-needed.
/// </summary>
public static class PrivateNames
{
    /// <summary>
    /// A reverse lookup of a private address (10/8, 172.16/12, 192.168/16, 100.64/10, 169.254/16, 127/8,
    /// fc00::/7, fe80::/10, ::1), or a name without a dot such as "nas".
    /// </summary>
    /// <param name="name">Lowercase, without the trailing dot.</param>
    public static bool IsPrivateQuestion(string name) =>
        name.Length > 0 && (!name.Contains('.') || IsPrivateReverseName(name));

    public static bool IsPrivateReverseName(string name)
    {
        const string v4 = ".in-addr.arpa", v6 = ".ip6.arpa";
        if (name.EndsWith(v4, StringComparison.Ordinal))
        {
            // Labels are the address backwards: "5.1.168.192" → read from the end.
            var labels = name[..^v4.Length].Split('.');
            if (labels.Length == 0 || !byte.TryParse(labels[^1], out var first))
                return false;
            var second = labels.Length >= 2 && byte.TryParse(labels[^2], out var b) ? b : (byte?)null;
            return first switch
            {
                10 or 127 => true,
                192 => second == 168,
                172 => second is >= 16 and <= 31,
                169 => second == 254,
                100 => second is >= 64 and <= 127,
                _ => false,
            };
        }

        if (name.EndsWith(v6, StringComparison.Ordinal))
        {
            // Nibbles backwards: the first hex digits of the address are the last labels.
            var nibbles = name[..^v6.Length].Split('.');
            if (nibbles.Length == 32 && nibbles[0] == "1" && nibbles.Skip(1).All(n => n == "0"))
                return true; // ::1
            if (nibbles.Length < 2 || !TryHex(nibbles[^1], out var a) || !TryHex(nibbles[^2], out var b2))
                return false;
            var firstByte = (a << 4) | b2;
            if ((firstByte & 0xFE) == 0xFC)
                return true; // fc00::/7
            return firstByte == 0xFE && nibbles.Length >= 3 && TryHex(nibbles[^3], out var c) && (c & 0xC) == 0x8; // fe80::/10
        }

        return false;
    }

    /// <summary>An address on your own network: private, link-local, shared (CGNAT, Tailscale) or loopback.</summary>
    public static bool IsPrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return bytes[0] == 10
                   || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                   || (bytes[0] == 192 && bytes[1] == 168)
                   || (bytes[0] == 169 && bytes[1] == 254)
                   || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
        return (bytes[0] & 0xFE) == 0xFC || address.IsIPv6LinkLocal;
    }

    private static bool TryHex(string nibble, out int value)
    {
        value = 0;
        if (nibble.Length != 1 || !Uri.IsHexDigit(nibble[0]))
            return false;
        value = Convert.ToInt32(nibble, 16);
        return true;
    }
}
