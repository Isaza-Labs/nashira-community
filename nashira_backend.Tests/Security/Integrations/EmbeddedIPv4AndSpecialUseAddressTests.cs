using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Addresses that carry an IPv4 address inside an IPv6 one are judged by the IPv4 address they
// carry, for every translation form a network may route: IPv4-mapped, IPv4-translated (SIIT),
// the NAT64 well-known prefix and the local-use NAT64 prefix 64:ff9b:1::/48 (every well-formed
// RFC 6052 position). The CGNAT-hosted metadata address and three special-use IPv4 ranges are
// refused whatever allowPrivate says. Checked through UrlGuard and through the pinned connector.
public class EmbeddedIPv4AndSpecialUseAddressTests
{
    private static UrlGuard Guard() => new(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance);

    public static TheoryData<string> AlwaysDenied => new()
    {
        // 169.254.169.254 in every embedding
        "64:ff9b:1::a9fe:a9fe",          // local-use NAT64, /96 position
        "64:ff9b:1:0:a9:fea9:fe00:0",    // local-use NAT64, /64 position
        "64:ff9b:1:a9:fe:a9fe::",        // local-use NAT64, /56 position
        "64:ff9b:1:a9fe:a9:fe00::",      // local-use NAT64, /48 position
        "::ffff:0:a9fe:a9fe",            // IPv4-translated
        // loopback and multicast in the new embeddings
        "64:ff9b:1::7f00:1",
        "::ffff:0:7f00:1",
        "64:ff9b:1::e000:1",
        // CGNAT-hosted metadata, in every form
        "100.100.100.200",
        "::ffff:100.100.100.200",
        "::ffff:0:6464:64c8",
        "64:ff9b::6464:64c8",
        "64:ff9b:1::6464:64c8",
        // special-use IPv4 ranges
        "198.18.0.1",
        "198.19.255.254",
        "192.0.0.1",
        "192.0.0.254",
        "192.88.99.1",
        // an address in the local-use prefix with no well-formed embedding (non-zero "u" octet)
        "64:ff9b:1:0:ff00::808:808",
    };

    public static TheoryData<string> PrivateOnly => new()
    {
        "64:ff9b:1:5db8:d8:2201:a00:5",    // 10.0.0.5 at /96 in local-use NAT64 (operator prefix whose other readings are public)
        "::ffff:0:a00:5",          // 10.0.0.5 IPv4-translated
        "64:ff9b:1:5db8:d8:2201:c0a8:10a", // 192.168.1.10, the same
        "100.64.0.1",              // other CGNAT addresses stay private-only
        "100.127.255.254",
        "100.100.100.201",         // the metadata address's neighbours stay ordinary CGNAT
    };

    public static TheoryData<string> Public => new()
    {
        "64:ff9b:1:5db8:d8:2201:808:808",  // 8.8.8.8 at /96 in local-use NAT64, every other reading public
        "::ffff:0:808:808",        // 8.8.8.8 IPv4-translated
        "64:ff9b:1:5db8:d8:2201:101:101",  // 1.1.1.1, the same operator prefix
        "198.20.0.1",              // just outside 198.18.0.0/15
        "198.17.255.254",
        "192.0.1.1",               // just outside 192.0.0.0/24
        "192.88.98.1",
    };

    private static string Url(string address) => address.Contains(':') ? $"http://[{address}]:8080/" : $"http://{address}:8080/";

    [Theory]
    [MemberData(nameof(AlwaysDenied))]
    public async Task Always_denied_through_urlguard_and_the_connector(string address)
    {
        foreach (var allowPrivate in new[] { false, true })
        {
            Assert.NotNull(EgressAddressPolicy.DenyReason(IPAddress.Parse(address), allowPrivate, out _));
            Assert.ThrowsAny<InvalidOperationException>(() => Guard().EnsureSafe(Url(address), allowPrivate));

            var sockets = new ForwardingConnector(1);
            var connector = new PinnedConnector(allowPrivate ? EgressPolicy.Private : EgressPolicy.Public,
                new ScriptedResolver([IPAddress.Parse(address)]), sockets);
            await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("target.test", 443, default));
            Assert.Empty(sockets.Requested);
        }
    }

    [Theory]
    [MemberData(nameof(PrivateOnly))]
    public async Task Private_inside_a_wrapper_passes_only_with_allow_private(string address)
    {
        Assert.Equal("private address", EgressAddressPolicy.DenyReason(IPAddress.Parse(address), false, out _));
        Assert.Null(EgressAddressPolicy.DenyReason(IPAddress.Parse(address), true, out _));
        Assert.ThrowsAny<InvalidOperationException>(() => Guard().EnsureSafe(Url(address), allowPrivate: false));
        Guard().EnsureSafe(Url(address), allowPrivate: true);

        var sockets = new ForwardingConnector(1);
        var strict = new PinnedConnector(EgressPolicy.Public, new ScriptedResolver([IPAddress.Parse(address)]), sockets);
        await Assert.ThrowsAsync<EgressRefusedException>(async () => await strict.ConnectAsync("target.test", 443, default));
        Assert.Empty(sockets.Requested);
    }

    [Theory]
    [MemberData(nameof(Public))]
    public async Task A_public_address_inside_a_wrapper_still_passes(string address)
    {
        Assert.Null(EgressAddressPolicy.DenyReason(IPAddress.Parse(address), false, out _));
        Guard().EnsureSafe(Url(address));

        // The connector dials the address it judged, as given (it does not rewrite it).
        var target = IPAddress.Parse(address);
        var sockets = new ForwardingConnector(1);
        var connector = new PinnedConnector(EgressPolicy.Public, new ScriptedResolver([target]), sockets);
        await Assert.ThrowsAnyAsync<Exception>(async () => await connector.ConnectAsync("target.test", 443, default)); // the test socket refuses
        Assert.Equal(target, Assert.Single(sockets.Requested).Address);
    }

    [Fact]
    public void The_local_use_embedding_is_read_at_every_well_formed_position()
    {
        var metadata = IPAddress.Parse("169.254.169.254");
        foreach (var form in new[] { "64:ff9b:1::a9fe:a9fe", "64:ff9b:1:0:a9:fea9:fe00:0", "64:ff9b:1:a9:fe:a9fe::", "64:ff9b:1:a9fe:a9:fe00::" })
        {
            Assert.Contains(metadata, EgressAddressPolicy.LocalUseNat64Readings(IPAddress.Parse(form)));
            Assert.NotNull(EgressAddressPolicy.DenyReason(IPAddress.Parse(form), true, out _));
        }
    }

    // :: is refused as the unspecified address, by name, whatever allowPrivate says; the rest of
    // ::/96 is refused as IPv4-compatible (and ::1 as loopback).
    [Fact]
    public void The_unspecified_address_is_refused_as_unspecified_and_the_rest_of_its_block_as_ipv4_compatible()
    {
        foreach (var allowPrivate in new[] { false, true })
        {
            Assert.Equal("IPv6 unspecified address", EgressAddressPolicy.DenyReason(IPAddress.IPv6Any, allowPrivate, out _));
            Assert.Equal("IPv4-compatible IPv6 address", EgressAddressPolicy.DenyReason(IPAddress.Parse("::a00:1"), allowPrivate, out _));
            Assert.Equal("loopback", EgressAddressPolicy.DenyReason(IPAddress.IPv6Loopback, allowPrivate, out _));
            var error = Assert.Throws<InvalidOperationException>(() => Guard().EnsureSafe("http://[::]:8080/", allowPrivate));
            Assert.StartsWith("Egress refused", error.Message);
        }
    }
}
