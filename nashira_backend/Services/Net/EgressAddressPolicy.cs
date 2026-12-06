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
// site-local, multicast, unspecified, IPv4-compatible, 6to4 and Teredo; and, also always, the
// CGNAT-hosted metadata address 100.100.100.200 and the special-use IPv4 ranges 198.18.0.0/15,
// 192.0.0.0/24 and 192.88.99.0/24. Addresses that embed an IPv4 address are judged by the
// address they embed: IPv4-mapped (::ffff:a.b.c.d), IPv4-translated (::ffff:0:a.b.c.d), the
// NAT64 well-known prefix (64:ff9b::a.b.c.d) and the local-use NAT64 prefix 64:ff9b:1::/48 at
// every well-formed RFC 6052 position.
public static class EgressAddressPolicy
{
    /// <summary>
    /// Why <paramref name="address"/> may not be connected to, as the fixed phrase UrlGuard has always
    /// used ("loopback", "private address", ...), or null when it is allowed. <paramref name="judged"/>
    /// is the address the rules were applied to (the embedded IPv4 for mapped and NAT64 forms).
    /// </summary>
    public static string? DenyReason(IPAddress address, bool allowPrivate, out IPAddress judged, bool allowLoopback = false)
    {
        // RFC 8215 local-use NAT64 (64:ff9b:1::/48): the IPv4 address can sit at any of the RFC 6052
        // positions for a prefix inside the /48 (/48, /56, /64, /96). Every well-formed embedding is
        // judged and one refused candidate refuses the address; an address in the prefix with no
        // well-formed embedding cannot be translated safely and is refused.
        if (IsNat64LocalUsePrefix(address))
        {
            judged = address;
            var candidates = LocalUseNat64Candidates(address).ToList();
            if (candidates.Count == 0) return "malformed NAT64 address";
            foreach (var candidate in candidates)
            {
                var reason = DenyReason(candidate, allowPrivate, out var inner, allowLoopback);
                if (reason is not null)
                {
                    judged = inner;
                    return reason;
                }
            }
            judged = candidates[0];
            return null;
        }

        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
            : IsNat64WellKnownPrefix(address) || IsIPv4Translated(address) ? new IPAddress(address.GetAddressBytes().AsSpan(12, 4))
            : address;
        judged = ip;

        if (IPAddress.IsLoopback(ip))
            return allowLoopback ? null : "loopback";

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();

            // Never bypassed by allowPrivate: the metadata address a provider hosts inside its
            // carrier-grade NAT range (100.100.100.200), and special-use ranges that are never a
            // destination an integration needs: benchmarking (198.18.0.0/15), IETF protocol
            // assignments (192.0.0.0/24) and the deprecated 6to4 relay anycast (192.88.99.0/24).
            if (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200) return "metadata address";
            if (b[0] == 198 && b[1] is 18 or 19) return "reserved address";
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return "reserved address";
            if (b[0] == 192 && b[1] == 88 && b[2] == 99) return "reserved address";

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

    // ::ffff:0:a.b.c.d (::ffff:0:0/96, RFC 2765 / 6145 IPv4-translated): bytes 8-9 are ffff, 10-11 zero,
    // and the last four bytes are an IPv4 address.
    internal static bool IsIPv4Translated(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var b = address.GetAddressBytes();
        return b.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0 && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0;
    }

    // 64:ff9b:1::/48 (RFC 8215), the local-use NAT64 prefix.
    internal static bool IsNat64LocalUsePrefix(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var b = address.GetAddressBytes();
        return b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01;
    }

    // The IPv4 addresses an RFC 6052 translator with a prefix of length 48, 56, 64 or 96 inside
    // 64:ff9b:1::/48 would connect to. A form counts only when it is well formed: bits 64-71 (the
    // "u" octet, byte 8) are zero and every suffix byte after the IPv4 address is zero.
    internal static IEnumerable<IPAddress> LocalUseNat64Candidates(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b[8] != 0) yield break;
        // prefix length -> (IPv4 byte positions, first suffix byte)
        (int[] Positions, int SuffixFrom)[] layouts =
        [
            ([6, 7, 9, 10], 11),   // /48
            ([7, 9, 10, 11], 12),  // /56
            ([9, 10, 11, 12], 13), // /64
            ([12, 13, 14, 15], 16), // /96
        ];
        foreach (var (positions, suffixFrom) in layouts)
        {
            if (suffixFrom < 16 && b.AsSpan(suffixFrom).IndexOfAnyExcept((byte)0) >= 0) continue;
            yield return new IPAddress(positions.Select(p => b[p]).ToArray());
        }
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
