using System.Net;
using System.Net.Sockets;

namespace nashira_backend.Services.Net;

// The address rules shared by UrlGuard (checked before a request is built) and the pinned
// connector (checked again at the socket, on the very address the connection goes to).
// Keeping one copy is the point: two copies of an SSRF list drift, and the one that is
// out of date is the one an attacker uses.
//
// RFC-1918 and carrier-grade NAT (100.64.0.0/10) pass only with allowPrivate. Everything
// else listed here is refused whatever allowPrivate says: loopback (unless the caller is
// the narrow self-call transport), link-local and the metadata address, 0.0.0.0/8,
// multicast, broadcast, the 240.0.0.0/4 reserved block, IPv6 unique-local, link-local,
// site-local, multicast, unspecified, IPv4-compatible, 6to4 and Teredo. IPv4-mapped
// (::ffff:a.b.c.d) and NAT64 well-known-prefix (64:ff9b::a.b.c.d) addresses are judged by
// the IPv4 address they embed.
public static class EgressAddressPolicy
{
    /// <summary>
    /// Why <paramref name="address"/> may not be connected to, as the fixed phrase UrlGuard has always
    /// used ("loopback", "private address", ...), or null when it is allowed. <paramref name="judged"/>
    /// is the address the rules were applied to (the embedded IPv4 for mapped and NAT64 forms).
    /// </summary>
    public static string? DenyReason(IPAddress address, bool allowPrivate, out IPAddress judged, bool allowLoopback = false)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
            : IsNat64WellKnownPrefix(address) ? new IPAddress(address.GetAddressBytes().AsSpan(12, 4))
            : address;
        judged = ip;

        if (IPAddress.IsLoopback(ip))
            return allowLoopback ? null : "loopback";

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            var isPrivate =
                b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                // 100.64.0.0/10, carrier-grade NAT (RFC 6598): shared address space
                // inside a provider's network, not a public destination.
                || (b[0] == 100 && b[1] is >= 64 and <= 127);

            if (isPrivate && !allowPrivate) return "private address";

            // Never bypassed by allowPrivate.
            if (b[0] == 169 && b[1] == 254) return "link-local address";
            if (b[0] == 0) return "reserved address";
            // 255.255.255.255 is checked before the block that contains it so the refusal names it.
            if (b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255) return "broadcast address";
            // 224.0.0.0/4: multicast is never a single HTTP server.
            if (b[0] >= 224 && b[0] <= 239) return "multicast address";
            // 240.0.0.0/4: reserved for future use (RFC 1112), not routable on the internet.
            if (b[0] >= 240) return "reserved address";
            return null;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            if ((bytes[0] & 0xfe) == 0xfc) return "IPv6 unique-local address";
            if (ip.IsIPv6LinkLocal) return "IPv6 link-local address";
            // fec0::/10, deprecated but still routed on some networks.
            if (ip.IsIPv6SiteLocal) return "IPv6 site-local address";
            // ff00::/8.
            if (bytes[0] == 0xff) return "IPv6 multicast address";
            // IPv4-compatible (::a.b.c.d, the whole ::/96 block) is deprecated and reserved; it can spell any
            // IPv4 target, so it is refused rather than mapped. Covers :: and ::1 as well.
            if (bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0) return "IPv4-compatible IPv6 address";
            if (ip.Equals(IPAddress.IPv6Any)) return "IPv6 unspecified address";
            // 6to4 (2002::/16) and Teredo (2001::/32) are deprecated tunnelling forms; both carry an
            // IPv4 address that a relay connects to, so they can spell any IPv4 target.
            if (bytes[0] == 0x20 && bytes[1] == 0x02) return "6to4 IPv6 address";
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 0) return "Teredo IPv6 address";
            return null;
        }

        // Neither IPv4 nor IPv6: nothing an HTTP client should connect to.
        return "unsupported address family";
    }

    // 64:ff9b::/96 (RFC 6052), the NAT64 well-known prefix: the last four bytes are an IPv4 address.
    internal static bool IsNat64WellKnownPrefix(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b
            && bytes.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0;
    }
}
