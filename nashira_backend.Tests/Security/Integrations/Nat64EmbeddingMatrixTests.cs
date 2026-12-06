using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// The embedded-IPv4 rule, tested over the whole matrix:
//   prefix   {64:ff9b::/96, 64:ff9b:1::/48, ::ffff:0:0/96 (mapped), ::ffff:0:0:0/96 (translated)}
// x layout   {/96, /64, /56, /48}           (the RFC 6052 byte positions of the IPv4 address)
// x embedded {8.8.8.8, 10.0.0.1, 100.64.0.1, 169.254.169.254, 100.100.100.200, 127.0.0.1, 0.0.0.0}
// x tail     {zero, non-zero}               (the bytes after the IPv4 address, where the layout has any)
// x u-octet  {zero, non-zero}               (byte 8, for the layouts that have one: /48, /56, /64)
// x allowPrivate {false, true}
// through EgressAddressPolicy.DenyReason, UrlGuard.EnsureSafe and the pinned connector.
//
// The rule (EgressAddressPolicy): mapped, translated and well-known-prefix addresses are judged by
// their last four bytes. A local-use address is judged by the IPv4 address read at every one of the
// four positions, whatever the suffix bits; readings in 0.0.0.0/8 are skipped (never a
// destination); an address with no other reading, or with a non-zero u-octet, is refused. Any
// other address in ::/8 is reserved and refused.
//
// The expected outcome of each generated row comes from Reference below, which implements that rule
// from this description with its own IPv4 range table, not from EgressAddressPolicy. Two further
// tests state the properties directly: a denied embedded address is refused whatever the other bits
// are (safety), and well-formed embeddings of allowed addresses pass at every position (liveness).
public class Nat64EmbeddingMatrixTests
{
    private enum Prefix { WellKnown, LocalUse, Mapped, Translated }

    private static readonly int[][] Layouts = [[12, 13, 14, 15], [9, 10, 11, 12], [7, 9, 10, 11], [6, 7, 9, 10]];
    private static readonly string[] LayoutNames = ["/96", "/64", "/56", "/48"];

    private static readonly (string Name, byte[] Bytes)[] Embedded =
    [
        ("public 8.8.8.8", [8, 8, 8, 8]),
        ("private 10.0.0.1", [10, 0, 0, 1]),
        ("cgnat 100.64.0.1", [100, 64, 0, 1]),
        ("metadata 169.254.169.254", [169, 254, 169, 254]),
        ("cgnat metadata 100.100.100.200", [100, 100, 100, 200]),
        ("loopback 127.0.0.1", [127, 0, 0, 1]),
        ("zero 0.0.0.0", [0, 0, 0, 0]),
    ];

    // ── the independent reference ───────────────────────────────────────────

    private static uint V4(byte[] a) => (uint)(a[0] << 24 | a[1] << 16 | a[2] << 8 | a[3]);

    private static bool InCidr(uint x, string net, int bits)
    {
        var n = V4(IPAddress.Parse(net).GetAddressBytes());
        var mask = bits == 0 ? 0u : uint.MaxValue << (32 - bits);
        return (x & mask) == (n & mask);
    }

    private static bool V4Denied(byte[] a, bool allowPrivate)
    {
        var x = V4(a);
        string[] always =
        [
            "0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "224.0.0.0/4", "240.0.0.0/4", "100.100.100.200/32",
            "198.18.0.0/15", "192.0.0.0/24", "192.88.99.0/24",
        ];
        string[] privateRanges = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10"];
        bool Any(string[] cidrs) => cidrs.Any(c => InCidr(x, c.Split('/')[0], int.Parse(c.Split('/')[1])));
        return Any(always) || (!allowPrivate && Any(privateRanges));
    }

    private static bool Reference(byte[] b, bool allowPrivate)
    {
        byte[] Last4() => b[12..16];
        bool Zero(int from, int to) => b[from..to].All(x => x == 0);

        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01)
        {
            if (b[8] != 0) return true;
            var readings = Layouts.Select(p => p.Select(i => b[i]).ToArray()).Where(r => r[0] != 0).ToList();
            return readings.Count == 0 || readings.Any(r => V4Denied(r, allowPrivate));
        }
        if (Zero(0, 10) && b[10] == 0xff && b[11] == 0xff) return V4Denied(Last4(), allowPrivate);
        if (Zero(0, 8) && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0) return V4Denied(Last4(), allowPrivate);
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && Zero(4, 12)) return V4Denied(Last4(), allowPrivate);
        return b[0] == 0; // the rest of ::/8: reserved, compatible, loopback, unspecified
    }

    // ── the generated matrix ────────────────────────────────────────────────

    private static byte[] Build(Prefix prefix, int layout, byte[] v4, bool tailNonZero, bool uNonZero)
    {
        var b = new byte[16];
        switch (prefix)
        {
            case Prefix.WellKnown: b[1] = 0x64; b[2] = 0xff; b[3] = 0x9b; break;
            case Prefix.LocalUse: b[1] = 0x64; b[2] = 0xff; b[3] = 0x9b; b[5] = 0x01; break;
            case Prefix.Mapped: b[10] = 0xff; b[11] = 0xff; break;
            case Prefix.Translated: b[8] = 0xff; b[9] = 0xff; break;
        }
        var positions = Layouts[layout];
        for (var i = 0; i < 4; i++) b[positions[i]] = v4[i];
        if (layout != 0)
        {
            // The tail is every byte after the IPv4 address; the u-octet is byte 8.
            for (var i = positions[3] + 1; i < 16; i++) b[i] = tailNonZero ? (byte)0x11 : (byte)0;
            b[8] = uNonZero ? (byte)0x5a : (byte)0;
        }
        return b;
    }

    private static IEnumerable<(string Label, byte[] Bytes)> Matrix()
    {
        var seen = new HashSet<string>();
        foreach (var prefix in Enum.GetValues<Prefix>())
            for (var layout = 0; layout < Layouts.Length; layout++)
                foreach (var (name, v4) in Embedded)
                    foreach (var tail in layout == 0 ? new[] { false } : new[] { false, true })
                        foreach (var u in layout == 0 ? new[] { false } : new[] { false, true })
                        {
                            var bytes = Build(prefix, layout, v4, tail, u);
                            if (!seen.Add(Convert.ToHexString(bytes))) continue;
                            yield return ($"{prefix} {LayoutNames[layout]} {name} tail={(tail ? "nonzero" : "zero")} u={(u ? "nonzero" : "zero")}", bytes);
                        }
    }

    public static TheoryData<string, string, bool, bool> MatrixRows()
    {
        var rows = new TheoryData<string, string, bool, bool>();
        foreach (var (label, bytes) in Matrix())
            foreach (var allowPrivate in new[] { false, true })
                rows.Add(label, new IPAddress(bytes).ToString(), allowPrivate, Reference(bytes, allowPrivate));
        return rows;
    }

    [Theory]
    [MemberData(nameof(MatrixRows))]
    public async Task Every_matrix_row_is_judged_the_same_by_the_policy_the_guard_and_the_connector(
        string label, string address, bool allowPrivate, bool expectedDenied)
    {
        _ = label;
        await AssertOutcome(IPAddress.Parse(address), allowPrivate, expectedDenied);
    }

    // ── literal rows ────────────────────────────────────────────────────────

    public static TheoryData<string, bool, bool, string> LiteralRows => new()
    {
        // address, allowPrivate, expectedDenied, why
        { "64:ff9b:1:a9fe:a9:fe01:808:808", false, true, "metadata at /48 behind a non-zero suffix, public at /96" },
        { "64:ff9b:1:a9fe:a9:fe01:808:808", true, true, "the same, allowPrivate does not open metadata" },
        { "64:ff9b:1:a9:fe:a9fe:808:808", false, true, "metadata at /56 behind a non-zero suffix" },
        { "64:ff9b:1:a9:fe:a9fe:808:808", true, true, "the same" },
        { "64:ff9b:1:0:a9:fea9:fe01:808", true, true, "metadata at /64 behind a non-zero suffix" },
        { "64:ff9b:1:a00:0:100::", false, true, "10.0.0.1 at /48: private" },
        { "64:ff9b:1:a00:0:100::", true, false, "10.0.0.1 at /48 with allowPrivate: the 0.0.0.0/8 readings at /56, /64, /96 are padding" },
        { "64:ff9b:1:a:0:1::", false, true, "10.0.0.1 at /56: private" },
        { "64:ff9b:1:a:0:1::", true, false, "10.0.0.1 at /56 with allowPrivate" },
        { "64:ff9b:1:808:8:800::", false, false, "8.8.8.8 at /48 (other readings 8.8.8.0, 8.8.0.0, 0.0.0.0)" },
        { "64:ff9b:1:8:8:808::", false, false, "8.8.8.8 at /56" },
        { "64:ff9b:1:0:8:808:800::", false, false, "8.8.8.8 at /64 (the /96 reading is 8.0.0.0)" },
        { "64:ff9b:1::808:808", false, false, "8.8.8.8 at /96 with a zero operator prefix" },
        { "64:ff9b:1::", true, true, "no destination: every reading is 0.0.0.0" },
        { "64:ff9b:1:0:5a00::808:808", true, true, "non-zero u-octet" },
        { "64:ff9b:1:80a:0:100::", false, true, "over-refusal: 8.10.0.1 at /48 reads 10.0.1.0 at /56" },
        { "64:ff9b:1:80a:0:100::", true, false, "the same with allowPrivate" },
        { "64:ff9b:0:a9fe:a9:fe00::", true, true, "well-known prefix with the address at /48: reserved" },
        { "64:ff9b::a9fe:a9fe", true, true, "well-known prefix, metadata" },
        { "64:ff9b::808:808", false, false, "well-known prefix, public" },
        { "::ffff:0:a9fe:a9fe", true, true, "translated, metadata" },
        { "::ffff:0:808:808", false, false, "translated, public" },
        { "::ffff:0:a00:1", false, true, "translated, private" },
        { "::ffff:0:a00:1", true, false, "translated, private with allowPrivate" },
        { "0:0:0:1::808:808", false, true, "other ::/8: reserved" },
    };

    [Theory]
    [MemberData(nameof(LiteralRows))]
    public async Task Literal_rows(string address, bool allowPrivate, bool expectedDenied, string why)
    {
        _ = why;
        Assert.Equal(expectedDenied, Reference(IPAddress.Parse(address).GetAddressBytes(), allowPrivate));
        await AssertOutcome(IPAddress.Parse(address), allowPrivate, expectedDenied);
    }

    // ── the properties, stated directly ─────────────────────────────────────

    // Safety: whatever the tail and u-octet bits, an embedded address that is denied (and is a
    // destination at all, so not in 0.0.0.0/8) is refused, in every prefix and at every layout.
    [Fact]
    public void A_denied_embedded_address_is_refused_whatever_the_other_bits_are()
    {
        var failures = new List<string>();
        foreach (var prefix in Enum.GetValues<Prefix>())
            for (var layout = 0; layout < Layouts.Length; layout++)
                foreach (var (name, v4) in Embedded.Where(e => e.Bytes[0] != 0))
                    foreach (var allowPrivate in new[] { false, true })
                    {
                        if (!V4Denied(v4, allowPrivate)) continue;
                        foreach (var tail in new[] { false, true })
                            foreach (var u in new[] { false, true })
                            {
                                var address = new IPAddress(Build(prefix, layout, v4, tail, u));
                                if (EgressAddressPolicy.DenyReason(address, allowPrivate, out _) is null)
                                    failures.Add($"{address} ({prefix} {LayoutNames[layout]} {name} tail={tail} u={u} allowPrivate={allowPrivate})");
                            }
                    }
        Assert.Empty(failures);
    }

    // Liveness: a well-formed embedding (zero tail, zero u-octet) of an address the policy allows
    // is allowed: every local-use position for 8.8.8.8, and 10.0.0.1 and 100.64.0.1 with
    // allowPrivate; and the /96 forms of the other prefixes.
    [Fact]
    public void A_well_formed_embedding_of_an_allowed_address_passes_at_every_position()
    {
        var failures = new List<string>();
        void Expect(Prefix prefix, int layout, byte[] v4, bool allowPrivate)
        {
            var address = new IPAddress(Build(prefix, layout, v4, tailNonZero: false, uNonZero: false));
            if (EgressAddressPolicy.DenyReason(address, allowPrivate, out _) is { } reason)
                failures.Add($"{address} ({prefix} {LayoutNames[layout]}) denied: {reason}");
        }
        for (var layout = 0; layout < Layouts.Length; layout++)
        {
            Expect(Prefix.LocalUse, layout, [8, 8, 8, 8], false);
            Expect(Prefix.LocalUse, layout, [10, 0, 0, 1], true);
            Expect(Prefix.LocalUse, layout, [100, 64, 0, 1], true);
        }
        foreach (var prefix in new[] { Prefix.WellKnown, Prefix.Mapped, Prefix.Translated })
        {
            Expect(prefix, 0, [8, 8, 8, 8], false);
            Expect(prefix, 0, [10, 0, 0, 1], true);
        }
        Assert.Empty(failures);
    }

    // ── shared check ────────────────────────────────────────────────────────

    private static readonly UrlGuard Guard = new(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance);

    private static async Task AssertOutcome(IPAddress address, bool allowPrivate, bool expectedDenied)
    {
        var reason = EgressAddressPolicy.DenyReason(address, allowPrivate, out _);
        Assert.True(expectedDenied == reason is not null, $"{address} allowPrivate={allowPrivate}: policy said {reason ?? "allowed"}");

        var url = $"http://[{address}]:8080/";
        var guardError = Record.Exception(() => Guard.EnsureSafe(url, allowPrivate));
        Assert.True(expectedDenied == guardError is not null, $"{address}: guard {(guardError is null ? "allowed" : "refused")}");
        if (guardError is not null)
            Assert.DoesNotContain(address.ToString(), guardError.Message, StringComparison.OrdinalIgnoreCase);

        var sockets = new ForwardingConnector(1);
        var connector = new PinnedConnector(allowPrivate ? EgressPolicy.Private : EgressPolicy.Public,
            new ScriptedResolver([address]), sockets);
        var connectError = await Record.ExceptionAsync(async () => await connector.ConnectAsync("target.test", 443, default));
        if (expectedDenied)
        {
            Assert.IsType<EgressRefusedException>(connectError);
            Assert.Empty(sockets.Requested);
        }
        else
        {
            Assert.IsNotType<EgressRefusedException>(connectError);       // the test socket itself refuses
            Assert.Equal(address, Assert.Single(sockets.Requested).Address);
        }
    }
}
