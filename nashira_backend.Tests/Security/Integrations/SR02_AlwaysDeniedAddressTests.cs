using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// SR-02 (Hybrid P0): metadata, link-local, multicast, broadcast and reserved destinations are
// refused whatever allowPrivate says. Written against UrlGuard's pre-existing API only, so it also
// runs against main, where the multicast / broadcast / 240/4 / ff00::/8 rows fail.
public class SR02_AlwaysDeniedAddressTests
{
    private static UrlGuard Guard() => new(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance);

    public static TheoryData<string> AlwaysDenied => new()
    {
        // metadata and link-local
        "169.254.169.254", "169.254.0.1", "[fe80::1]", "[::ffff:169.254.169.254]",
        // IPv4 multicast 224.0.0.0/4
        "224.0.0.1", "224.0.0.251", "239.255.255.250", "[::ffff:224.0.0.1]", "[64:ff9b::e000:1]",
        // broadcast and 240.0.0.0/4 reserved
        "255.255.255.255", "240.0.0.1", "250.1.2.3", "254.255.255.254",
        "[::ffff:255.255.255.255]", "[::ffff:240.0.0.1]", "[64:ff9b::f000:1]",
        // IPv6 multicast ff00::/8
        "[ff02::1]", "[ff05::1:3]", "[ff0e::101]",
        // loopback and 0/8, unchanged
        "127.0.0.1", "0.0.0.1",
    };

    [Theory]
    [MemberData(nameof(AlwaysDenied))]
    public void SR02_urlguard_refuses_with_either_allow_private_value(string host)
    {
        foreach (var allowPrivate in new[] { false, true })
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => Guard().EnsureSafe($"http://{host}:8080/", allowPrivate));
            Assert.StartsWith("Egress refused", error.Message);
            Assert.DoesNotContain(host.Trim('[', ']'), error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.1.10")]
    [InlineData("100.64.0.1")]
    public void SR02_private_ranges_still_pass_only_with_allow_private(string host)
    {
        Assert.Throws<InvalidOperationException>(() => Guard().EnsureSafe($"http://{host}/", allowPrivate: false));
        Guard().EnsureSafe($"http://{host}/", allowPrivate: true);
    }

    [Theory]
    [InlineData("223.255.255.254")] // last address below multicast
    [InlineData("203.0.113.10")]
    [InlineData("[2606:4700:4700::1111]")]
    public void SR02_public_neighbours_of_the_new_blocks_still_pass(string host)
        => Guard().EnsureSafe($"https://{host}/");
}
