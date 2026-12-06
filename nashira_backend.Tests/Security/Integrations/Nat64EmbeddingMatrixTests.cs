using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// The embedded-IPv4 rule, tested over the whole matrix
//   prefix       {64:ff9b::/96, 64:ff9b:1::/48, ::ffff:0:0/96 (mapped), ::ffff:0:0:0/96 (translated)}
// x layout       {/96, /64, /56, /48}   (where the IPv4 address is written)
// x embedded     every always-denied range, 0.0.0.0/8, every RFC 1918 range, CGNAT, and public addresses
// x tail         {zero, non-zero}       (the bytes after the IPv4 address, where the layout has any)
// x u-octet      {zero, non-zero}       (bits 64-71, for the layouts that have one)
// x operator     {zero, public-looking} (the local-use prefix bits the layout leaves free)
// x allowPrivate {false, true}
// through EgressAddressPolicy.DenyReason, UrlGuard.EnsureSafe and the pinned connector.
//
// The expected outcome is derived from the REQUIREMENT, not from the production code:
// - an address in 64:ff9b:1::/48 is refused if ANY reading a translator could extract is in a
//   denied range (0.0.0.0/8 included), or if its u-octet is not zero; otherwise it is allowed;
// - an address that is exactly mapped, translated or well-known-prefix is judged by its last 32 bits;
// - anything else in ::/8 is refused.
// The readings are computed from the RFC 6052 definition (the 32 bits after a prefix of length L,
// skipping bits 64-71), bit by bit; the addresses are built from the RFC's byte-position figure. The
// denied ranges are listed here, separately from the production policy.
public class Nat64EmbeddingMatrixTests
{
    public enum Prefix { WellKnown, LocalUse, Mapped, Translated }

    // RFC 6052 section 2.2, figure 1: byte positions of the IPv4 address for each prefix length.
    private static readonly (string Name, int[] Bytes)[] Layouts =
    [
        ("/96", [12, 13, 14, 15]),
        ("/64", [9, 10, 11, 12]),
        ("/56", [7, 9, 10, 11]),
        ("/48", [6, 7, 9, 10]),
    ];

    private static readonly string[] Embedded =
    [
        // public
        "8.8.8.8", "1.2.3.4", "93.184.216.34",
        // 0.0.0.0/8
        "0.0.0.0", "0.0.0.1", "0.1.2.3",
        // always denied
        "127.0.0.1", "169.254.169.254", "169.254.0.1", "100.100.100.200", "224.0.0.1", "239.255.255.250",
        "240.0.0.1", "255.255.255.255", "198.18.0.1", "198.19.255.254", "192.0.0.1", "192.88.99.1",
        // private (RFC 1918 and CGNAT)
        "10.0.0.1", "10.255.255.254", "172.16.0.1", "172.31.255.254", "192.168.1.1", "100.64.0.1", "100.127.255.254",
    ];

    // ── the requirement ─────────────────────────────────────────────────────

    private static readonly (string Net, int Bits)[] AlwaysDenied =
    [
        ("0.0.0.0", 8), ("127.0.0.0", 8), ("169.254.0.0", 16), ("224.0.0.0", 4), ("240.0.0.0", 4),
        ("100.100.100.200", 32), ("198.18.0.0", 15), ("192.0.0.0", 24), ("192.88.99.0", 24),
    ];

    private static readonly (string Net, int Bits)[] Private =
    [
        ("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16), ("100.64.0.0", 10),
    ];

    private static bool In(uint v4, (string Net, int Bits) range)
    {
        var b = IPAddress.Parse(range.Net).GetAddressBytes();
        var net = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        var mask = range.Bits == 0 ? 0u : uint.MaxValue << (32 - range.Bits);
        return (v4 & mask) == (net & mask);
    }

    private static bool Denied(uint v4, bool allowPrivate) =>
        AlwaysDenied.Any(r => In(v4, r)) || (!allowPrivate && Private.Any(r => In(v4, r)));

    private static bool Bit(byte[] address, int i) => (address[i / 8] >> (7 - i % 8) & 1) == 1;

    // RFC 6052: the 32 bits that follow a prefix of length L, skipping bits 64-71.
    private static uint ReadingAt(byte[] address, int prefixLength)
    {
        uint v = 0;
        var taken = 0;
        for (var i = prefixLength; taken < 32; i++)
        {
            if (i is >= 64 and < 72) continue;
            v = v << 1 | (Bit(address, i) ? 1u : 0u);
            taken++;
        }
        return v;
    }

    private static bool Expected(byte[] a, bool allowPrivate)
    {
        bool Bytes(int from, params byte[] expected) => expected.Select((x, k) => a[from + k] == x).All(t => t);
        bool Zero(int from, int to) => Enumerable.Range(from, to - from).All(k => a[k] == 0);
        uint Last32() => ReadingAt(a, 96);

        if (Bytes(0, 0x00, 0x64, 0xff, 0x9b, 0x00, 0x01))
            return a[8] != 0 || new[] { 48, 56, 64, 96 }.Any(l => Denied(ReadingAt(a, l), allowPrivate));
        if (Zero(0, 10) && Bytes(10, 0xff, 0xff)) return Denied(Last32(), allowPrivate);                      // mapped
        if (Zero(0, 8) && Bytes(8, 0xff, 0xff, 0x00, 0x00)) return Denied(Last32(), allowPrivate);            // translated
        if (Bytes(0, 0x00, 0x64, 0xff, 0x9b) && Zero(4, 12)) return Denied(Last32(), allowPrivate);           // well-known
        return a[0] == 0; // the rest of ::/8
    }

    // ── the generated matrix ────────────────────────────────────────────────

    private static readonly byte[] PublicOperatorBits = [0x5d, 0xb8, 0x00, 0xd8, 0x22, 0x01]; // bytes 6..11, u-octet zero

    private static byte[] Build(Prefix prefix, int layout, string v4, bool tailNonZero, bool uNonZero, bool publicOperator)
    {
        var a = new byte[16];
        switch (prefix)
        {
            case Prefix.WellKnown: a[1] = 0x64; a[2] = 0xff; a[3] = 0x9b; break;
            case Prefix.LocalUse: a[1] = 0x64; a[2] = 0xff; a[3] = 0x9b; a[5] = 0x01; break;
            case Prefix.Mapped: a[10] = 0xff; a[11] = 0xff; break;
            case Prefix.Translated: a[8] = 0xff; a[9] = 0xff; break;
        }
        if (publicOperator) PublicOperatorBits.CopyTo(a, 6);
        var positions = Layouts[layout].Bytes;
        var bytes = IPAddress.Parse(v4).GetAddressBytes();
        for (var i = 0; i < 4; i++) a[positions[i]] = bytes[i];
        if (layout != 0)
        {
            for (var i = positions[3] + 1; i < 16; i++) a[i] = tailNonZero ? (byte)0x11 : (byte)0;
            a[8] = uNonZero ? (byte)0x5a : (byte)0;
        }
        return a;
    }

    private static IEnumerable<(string Label, byte[] Bytes)> Matrix(Prefix prefix)
    {
        var seen = new HashSet<string>();
        for (var layout = 0; layout < Layouts.Length; layout++)
            foreach (var v4 in Embedded)
                foreach (var tail in layout == 0 ? new[] { false } : new[] { false, true })
                    foreach (var u in layout == 0 ? new[] { false } : new[] { false, true })
                        foreach (var op in prefix == Prefix.LocalUse ? new[] { false, true } : new[] { false })
                        {
                            var a = Build(prefix, layout, v4, tail, u, op);
                            if (seen.Add(Convert.ToHexString(a)))
                                yield return ($"{prefix} {Layouts[layout].Name} {v4} tail={(tail ? 1 : 0)} u={(u ? 1 : 0)} op={(op ? 1 : 0)}", a);
                        }
    }

    private static readonly UrlGuard Guard = new(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance);

    [Theory]
    [InlineData(Prefix.LocalUse)]
    [InlineData(Prefix.WellKnown)]
    [InlineData(Prefix.Mapped)]
    [InlineData(Prefix.Translated)]
    public async Task Every_matrix_address_is_judged_as_the_requirement_says_by_the_policy_the_guard_and_the_connector(Prefix prefix)
    {
        var failures = new List<string>();
        var rows = 0;
        foreach (var (label, bytes) in Matrix(prefix))
            foreach (var allowPrivate in new[] { false, true })
            {
                rows++;
                var problem = await Check(new IPAddress(bytes), allowPrivate, Expected(bytes, allowPrivate));
                if (problem is not null) failures.Add($"{label} allowPrivate={allowPrivate}: {problem}");
            }
        Assert.True(rows > 100, $"only {rows} rows");
        Assert.Empty(failures);
    }

    // ── literal rows ────────────────────────────────────────────────────────

    public static TheoryData<string, bool, bool, string> LiteralRows => new()
    {
        // address, allowPrivate, expectedDenied, why
        { "64:ff9b:1::100:0", true, true, "/64 reading 0.0.0.1 (the /96 reading 1.0.0.0 is public)" },
        { "64:ff9b:1:808::111:1111", true, true, "/64 reading 0.0.0.1 behind a non-zero suffix" },
        { "64:ff9b:1:800::808:808", true, true, "/56 reading 0.0.0.0 behind a non-zero tail" },
        { "64:ff9b:1:808:8:808:0:1", true, true, "/96 reading 0.0.0.1 beside public readings" },
        { "64:ff9b:1:808:8:808::", true, true, "/96 reading 0.0.0.0 beside public readings" },
        { "64:ff9b:1:a9fe:a9:fe01:808:808", true, true, "metadata at /48 behind a non-zero suffix, public at /96" },
        { "64:ff9b:1:a9:fe:a9fe:808:808", true, true, "metadata at /56 behind a non-zero suffix" },
        { "64:ff9b:1:0:a9:fea9:fe01:808", true, true, "metadata at /64 behind a non-zero suffix" },
        { "64:ff9b:1::a9fe:a9fe", true, true, "metadata at /96" },
        { "64:ff9b:1:a00:0:100::", true, true, "10.0.0.1 at /48: refused, its /96 reading is 0.0.0.0" },
        { "64:ff9b:1:a:0:1::", true, true, "10.0.0.1 at /56: refused, its /48 reading is 0.10.0.0" },
        { "64:ff9b:1:808:8:800::", false, true, "8.8.8.8 at /48 with zero padding: refused (over-refusal by design)" },
        { "64:ff9b:1::808:808", false, true, "8.8.8.8 at /96 with a zero operator prefix: refused, its /48 reading is 0.0.0.0" },
        { "64:ff9b:1:5db8:d8:2201:808:808", false, false, "8.8.8.8 at /96 with an operator prefix whose readings are all public" },
        { "64:ff9b:1:5db8:d8:2201:a00:1", false, true, "10.0.0.1 at /96, public operator prefix, without allowPrivate" },
        { "64:ff9b:1:5db8:d8:2201:a00:1", true, false, "the same with allowPrivate" },
        { "64:ff9b:1::", true, true, "every reading is 0.0.0.0" },
        { "64:ff9b:1:5db8:5a00:2201:808:808", true, true, "non-zero u-octet" },
        { "64:ff9b:0:a9fe:a9:fe00::", true, true, "well-known prefix with the address at /48: reserved" },
        { "64:ff9b::a9fe:a9fe", true, true, "well-known prefix, metadata" },
        { "64:ff9b::1", true, true, "well-known prefix, 0.0.0.1" },
        { "64:ff9b::808:808", false, false, "well-known prefix, public" },
        { "::ffff:0.0.0.1", true, true, "mapped, 0.0.0.1" },
        { "::ffff:0:0:1", true, true, "translated, 0.0.0.1" },
        { "::ffff:0:808:808", false, false, "translated, public" },
        { "::ffff:0:a00:1", false, true, "translated, private" },
        { "::ffff:0:a00:1", true, false, "translated, private with allowPrivate" },
        { "0:0:0:1::808:808", false, true, "other ::/8: reserved" },
    };

    [Theory]
    [MemberData(nameof(LiteralRows))]
    public async Task Literal_rows(string address, bool allowPrivate, bool expectedDenied, string why)
    {
        Assert.True(expectedDenied == Expected(IPAddress.Parse(address).GetAddressBytes(), allowPrivate),
            $"the literal row disagrees with the requirement: {why}");
        var problem = await Check(IPAddress.Parse(address), allowPrivate, expectedDenied);
        Assert.True(problem is null, $"{address} ({why}): {problem}");
    }

    // The bit-level reading agrees with the RFC's byte figure on a known example, so the oracle is
    // checked against something other than itself.
    [Fact]
    public void The_rfc_reading_matches_the_rfc_figure()
    {
        var a = IPAddress.Parse("64:ff9b:1:c000:2:2100::").GetAddressBytes(); // 192.0.2.33 at /48 (RFC 6052 section 2.4 shape)
        Assert.Equal(0xC0000221u, ReadingAt(a, 48));
        var b = IPAddress.Parse("64:ff9b::192.0.2.33").GetAddressBytes();
        Assert.Equal(0xC0000221u, ReadingAt(b, 96));
    }

    // The /32 and /40 layouts are not readings of this block: a /32 or /40 prefix is shorter than
    // 64:ff9b:1::/48, and inside the block those positions start in its fixed bits (0x0001 at bits
    // 32-47), so they read 0.1.x.x and 1.x.x.x whatever the address holds. They cannot carry an
    // internal target, and the rule does not judge them: an address whose four readings are public is
    // allowed although its /32 position reads a 0.0.0.0/8 address.
    [Theory]
    [InlineData("64:ff9b:1::")]
    [InlineData("64:ff9b:1:5db8:d8:2201:808:808")]
    [InlineData("64:ff9b:1:a9fe:a9:fe00::")]
    [InlineData("64:ff9b:1:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("64:ff9b:1:7f00:0:100::")]
    public void The_32_and_40_positions_inside_the_block_hold_its_fixed_bits(string address)
    {
        var a = IPAddress.Parse(address).GetAddressBytes();
        Assert.Equal(0x0001u, ReadingAt(a, 32) >> 16);   // 0.1.x.x
        Assert.Equal(0x01u, ReadingAt(a, 40) >> 24);     // 1.x.x.x
    }

    [Fact]
    public async Task An_all_public_local_use_address_is_allowed_although_its_32_position_reads_zero_slash_eight()
    {
        var address = IPAddress.Parse("64:ff9b:1:5db8:d8:2201:808:808");
        var a = address.GetAddressBytes();
        Assert.True(Denied(ReadingAt(a, 32), allowPrivate: true));                         // 0.1.93.184
        Assert.False(new[] { 48, 56, 64, 96 }.Any(l => Denied(ReadingAt(a, l), allowPrivate: false)));
        Assert.Null(await Check(address, allowPrivate: false, expectedDenied: false));
    }

    // ── shared check ────────────────────────────────────────────────────────

    private static async Task<string?> Check(IPAddress address, bool allowPrivate, bool expectedDenied)
    {
        var reason = EgressAddressPolicy.DenyReason(address, allowPrivate, out _);
        if (expectedDenied != reason is not null) return $"policy said {reason ?? "allowed"}";

        var guardError = Record.Exception(() => Guard.EnsureSafe($"http://[{address}]:8080/", allowPrivate));
        if (expectedDenied != guardError is not null) return $"guard {(guardError is null ? "allowed" : "refused")}";
        if (guardError is not null && guardError.Message.Contains(address.ToString(), StringComparison.OrdinalIgnoreCase))
            return "guard message names the address";

        var sockets = new ForwardingConnector(1);
        var connector = new PinnedConnector(allowPrivate ? EgressPolicy.Private : EgressPolicy.Public,
            new ScriptedResolver([address]), sockets);
        var connectError = await Record.ExceptionAsync(async () => await connector.ConnectAsync("target.test", 443, default));
        if (expectedDenied)
        {
            if (connectError is not EgressRefusedException) return $"connector: {connectError?.GetType().Name ?? "connected"}";
            if (sockets.Requested.Count != 0) return "connector dialled";
        }
        else
        {
            if (connectError is EgressRefusedException) return "connector refused";
            if (sockets.Requested.Count != 1 || !sockets.Requested[0].Address.Equals(address)) return "connector did not dial the address";
        }
        return null;
    }
}
