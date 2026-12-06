using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Extra Hybrid P0 regressions for the self-call transport: host spelling, userinfo, IDN,
// and addresses that stay refused when the endpoint itself is the trusted one.
public class GrokP0SelfCallVariantTests
{
    [Fact]
    public async Task GrokP0_a_case_variant_of_the_self_host_connects_to_loopback()
    {
        await using var server = new LoopbackHttpServer();
        var sockets = new GrokP0RecordingConnector();
        var direct = new PinnedConnector(
            EgressPolicy.Self("localhost", server.Port), new ScriptedResolver([IPAddress.Loopback]), sockets);
        await direct.ConnectAsync("LOCALHOST", server.Port, default);

        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);
        using var response = await http.GetAsync($"http://LOCALHOST:{server.Port}/api/workflows");

        Assert.Equal(IPAddress.Loopback, Assert.Single(sockets.Requested).Address);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(IPAddress.Loopback, Assert.Single(connector.Requested).Address);
    }

    [Theory]
    [InlineData("localhost.")]
    [InlineData("user:pass@localhost")]
    [InlineData("localhosT.evil.test")]
    [InlineData("[::1]")]
    [InlineData("0:0:0:0:0:0:0:1")]
    public async Task GrokP0_a_different_spelling_of_the_self_endpoint_is_refused(string host)
    {
        var sockets = new GrokP0RecordingConnector();
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        var connector = new PinnedConnector(EgressPolicy.Self("localhost", 8080), resolver, sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync(host, 8080, default));

        Assert.Equal("not_self_endpoint", error.Reason);
        Assert.Empty(sockets.Requested);
        Assert.Equal(0, resolver.Calls);
        Assert.DoesNotContain(host, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GrokP0_userinfo_on_the_self_url_still_reaches_only_that_endpoint()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        using var response = await http.GetAsync($"http://user:pass@localhost:{server.Port}/api/workflows");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(IPAddress.Loopback, Assert.Single(connector.Requested).Address);
    }

    [Fact]
    public void GrokP0_same_origin_follows_scheme_host_and_port()
    {
        Assert.True(RestOperationExecutor.IsSameOrigin("http://LOCALHOST:8080/a", "http://localhost:8080/b"));
        Assert.True(RestOperationExecutor.IsSameOrigin("http://user:secret@localhost:8080/a", "http://localhost:8080/b"));
        Assert.False(RestOperationExecutor.IsSameOrigin("http://localhost:8080@evil.test:8080/", "http://localhost:8080/"));
        Assert.False(RestOperationExecutor.IsSameOrigin("http://localhost:8080/", "http://localhost:8081/"));
        Assert.False(RestOperationExecutor.IsSameOrigin("https://localhost:8080/", "http://localhost:8080/"));
        Assert.False(RestOperationExecutor.IsSameOrigin("http://l\u03bccalhost:8080/", "http://localhost:8080/"));
    }

    [Fact]
    public async Task GrokP0_punycode_and_unicode_of_a_self_host_fail_closed_at_the_connector()
    {
        const string unicode = "bücher.example";
        var puny = new IdnMapping().GetAscii(unicode);
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Self(unicode, 443), new ScriptedResolver([IPAddress.Loopback]), sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync(puny, 443, default));

        Assert.NotEqual(unicode, puny);
        Assert.Equal("not_self_endpoint", error.Reason);
        Assert.Empty(sockets.Requested);
    }

    [Fact]
    public async Task GrokP0_the_registered_self_client_connects_to_the_idn_host_it_stored()
    {
        const string unicode = "bücher.example";
        var puny = new IdnMapping().GetAscii(unicode);
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([IPAddress.Loopback]),
            connector,
            config: new Dictionary<string, string?> { ["Ai:SelfBaseUrl"] = $"http://{unicode}:{server.Port}" });
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        using var response = await http.GetAsync($"http://{puny}:{server.Port}/api/workflows");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(IPAddress.Loopback, Assert.Single(connector.Requested).Address);
    }

    [Fact]
    public async Task GrokP0_a_homoglyph_of_the_self_host_is_refused()
    {
        var host = "l\u03bccalhost";
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => http.GetAsync($"http://{host}:{server.Port}/api/workflows"));

        Assert.Equal("not_self_endpoint", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
    }

    [Fact]
    public async Task GrokP0_a_bracketed_loopback_matches_the_self_host_after_normalization()
    {
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Self("[::1]", 9), new ScriptedResolver([IPAddress.IPv6Loopback]), sockets);

        await connector.ConnectAsync("[::1]", 9, default);

        Assert.Equal(IPAddress.IPv6Loopback, Assert.Single(sockets.Requested).Address);
        Assert.Equal(9, sockets.Requested[0].Port);
    }

    [Fact]
    public async Task GrokP0_allow_internal_does_not_widen_the_self_host()
    {
        var resolver = new ScriptedResolver([IPAddress.Parse("169.254.169.254")]);
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Self("localhost", 8080), resolver, sockets, allowInternal: true);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("evil.test", 8080, default));

        Assert.Equal("not_self_endpoint", error.Reason);
        Assert.Empty(sockets.Requested);
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task GrokP0_allow_internal_skips_address_judging_for_the_self_host()
    {
        var metadata = IPAddress.Parse("169.254.169.254");
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Self("localhost", 8080), new ScriptedResolver([metadata]), sockets, allowInternal: true);

        await connector.ConnectAsync("localhost", 8080, default);

        Assert.Equal(metadata, Assert.Single(sockets.Requested).Address);
    }

    [Fact]
    public async Task GrokP0_self_refuses_a_metadata_address_mixed_with_loopback()
    {
        var sockets = new GrokP0RecordingConnector();
        var answers = new[] { IPAddress.Loopback, IPAddress.Parse("169.254.169.254") };
        var connector = new PinnedConnector(EgressPolicy.Self("localhost", 8080), new ScriptedResolver(answers), sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("localhost", 8080, default));

        Assert.Equal("link-local address", error.Reason);
        Assert.Empty(sockets.Requested);
    }

    [Theory]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b::a00:1")]
    public async Task GrokP0_self_dials_mapped_or_nat64_loopback_and_private_answers(string literal)
    {
        var address = IPAddress.Parse(literal);
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(EgressPolicy.Self("localhost", 8080), new ScriptedResolver([address]), sockets);

        await connector.ConnectAsync("localhost", 8080, default);

        Assert.Equal(address, Assert.Single(sockets.Requested).Address);
    }

    [Theory]
    [InlineData("64:ff9b::a9fe:a9fe", "link-local address")]
    [InlineData("fe80::1", "IPv6 link-local address")]
    [InlineData("ff02::1", "IPv6 multicast address")]
    public async Task GrokP0_self_still_refuses_metadata_link_local_and_multicast(string literal, string reason)
    {
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Self("localhost", 8080), new ScriptedResolver([IPAddress.Parse(literal)]), sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("localhost", 8080, default));

        Assert.Equal(reason, error.Reason);
        Assert.Empty(sockets.Requested);
        Assert.DoesNotContain(literal, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string?> SelfAt(int port) => new() { ["Ai:SelfBaseUrl"] = $"http://localhost:{port}" };
}
