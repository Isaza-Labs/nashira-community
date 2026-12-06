using System.Net;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// SR-02 at the socket (Hybrid P0): the pinned connector applies the same always-denied list as
// UrlGuard, for the public and the private policy alike, before anything is dialled.
public class SR02_PinnedConnectorDeniedTests
{
    public static TheoryData<string> AlwaysDenied => new()
    {
        "169.254.169.254", "169.254.0.1", "fe80::1", "::ffff:169.254.169.254",
        "224.0.0.1", "239.255.255.250", "::ffff:224.0.0.1", "64:ff9b::e000:1",
        "255.255.255.255", "240.0.0.1", "ff02::1", "ff05::1:3",
        "127.0.0.1", "::1", "0.0.0.1", "fd00::1", "2002:7f00:1::1",
    };

    [Theory]
    [MemberData(nameof(AlwaysDenied))]
    public async Task SR02_connector_refuses_for_the_public_and_the_private_policy(string address)
    {
        foreach (var policy in new[] { EgressPolicy.Public, EgressPolicy.Private })
        {
            var sockets = new ForwardingConnector(1);
            var connector = new PinnedConnector(policy, new ScriptedResolver([IPAddress.Parse(address)]), sockets);

            var refused = await Assert.ThrowsAsync<EgressRefusedException>(
                async () => await connector.ConnectAsync("target.test", 443, default));

            Assert.DoesNotContain(address, refused.Message); // the resolved address is not echoed
            Assert.Empty(sockets.Requested);
        }
    }

    [Fact]
    public async Task SR02_an_ip_literal_host_is_judged_without_a_lookup()
    {
        var resolver = new ScriptedResolver([EgressTestKit.PublicTestAddress]);
        var connector = new PinnedConnector(EgressPolicy.Private, resolver, new ForwardingConnector(1));

        await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("169.254.169.254", 80, default));
        await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("[ff02::1]", 80, default));
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public void SR02_policy_table_matches_urlguard_for_every_new_block()
    {
        foreach (var a in new[] { "224.0.0.1", "239.255.255.255", "240.0.0.0", "255.255.255.255", "ff00::1", "ffff::1" })
            foreach (var allowPrivate in new[] { false, true })
                Assert.NotNull(EgressAddressPolicy.DenyReason(IPAddress.Parse(a), allowPrivate, out _));
        Assert.Null(EgressAddressPolicy.DenyReason(IPAddress.Parse("223.255.255.255"), false, out _));
    }
}
