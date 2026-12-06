using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Extra Hybrid P0 regressions: connection pools stay split by policy, and the OAuth
// metadata, token, and refresh calls use that pinned path.
public class GrokP0PoolAndOauthTests
{
    [Fact]
    public async Task GrokP0_a_public_connection_is_not_reused_by_the_private_policy()
    {
        await using var server = new LoopbackHttpServer();
        var publicAddress = EgressTestKit.PublicTestAddress;
        var privateAddress = IPAddress.Parse("10.1.2.3");
        var resolver = new ScriptedResolver([publicAddress], [privateAddress]);
        var connector = new ForwardingConnector(server.Port, publicAddress, privateAddress);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"http://pool.test:{server.Port}/";

        using (var pub = factory.CreateClient(EgressClients.Name("rest_call", allowPrivate: false)))
        using (var ok = await pub.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        using (var priv = factory.CreateClient(EgressClients.Name("rest_call", allowPrivate: true)))
        using (var ok = await priv.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        Assert.Equal(2, resolver.Calls);
        Assert.Equal([publicAddress, privateAddress], connector.Requested.Select(e => e.Address).ToArray());
        Assert.Equal(2, server.Connections);
    }

    [Fact]
    public async Task GrokP0_mcp_public_and_private_clients_do_not_share_a_pool()
    {
        await using var server = new LoopbackHttpServer();
        var publicAddress = EgressTestKit.PublicTestAddress;
        var privateAddress = IPAddress.Parse("10.8.8.8");
        var resolver = new ScriptedResolver([publicAddress], [privateAddress]);
        var connector = new ForwardingConnector(server.Port, publicAddress, privateAddress);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"http://mcp-pool.test:{server.Port}/";

        using (var pub = factory.CreateClient(McpHttpClients.For(tlsSkipVerify: false, allowPrivateNetwork: false)))
        using (var ok = await pub.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var priv = factory.CreateClient(McpHttpClients.For(tlsSkipVerify: false, allowPrivateNetwork: true)))
        using (var ok = await priv.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        Assert.Equal(2, resolver.Calls);
        Assert.Equal(privateAddress, connector.Requested[1].Address);
        Assert.Equal(2, server.Connections);
    }

    [Fact]
    public async Task GrokP0_a_self_call_connection_is_not_reused_by_the_private_client()
    {
        await using var server = new LoopbackHttpServer();
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            resolver, connector, config: new Dictionary<string, string?> { ["Ai:SelfBaseUrl"] = $"http://localhost:{server.Port}" });
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"http://localhost:{server.Port}/api/workflows";

        using (var self = factory.CreateClient(EgressClients.RestSelf))
        using (var ok = await self.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        using var priv = factory.CreateClient(EgressClients.Name("rest_call", allowPrivate: true));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => priv.GetAsync(url));

        Assert.Equal("loopback", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Equal(IPAddress.Loopback, Assert.Single(connector.Requested).Address);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task GrokP0_two_public_base_names_resolve_on_their_own()
    {
        await using var server = new LoopbackHttpServer();
        var address = EgressTestKit.PublicTestAddress;
        var resolver = new ScriptedResolver([address]);
        var connector = new ForwardingConnector(server.Port, address);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"http://names.test:{server.Port}/";

        using (var rest = factory.CreateClient("rest_call"))
        using (var ok = await rest.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var integration = factory.CreateClient("integration"))
        using (var ok = await integration.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        Assert.Equal(2, resolver.Calls);
        Assert.Equal(2, server.Connections);
    }

    [Theory]
    [InlineData(false, "169.254.169.254")]
    [InlineData(true, "169.254.169.254")]
    [InlineData(true, "::ffff:127.0.0.1")]
    [InlineData(true, "64:ff9b::a9fe:a9fe")]
    [InlineData(false, "::ffff:169.254.169.254")]
    [InlineData(false, "64:ff9b::7f00:1")]
    public async Task GrokP0_oauth_token_and_refresh_refuse_a_mixed_answer(bool allowPrivate, string badLiteral)
    {
        await using var listener = new LoopbackHttpServer();
        var bad = IPAddress.Parse(badLiteral);
        var connector = new ForwardingConnector(listener.Port, EgressTestKit.PublicTestAddress, bad);
        using var provider = EgressTestKit.Provider(new ScriptedResolver([EgressTestKit.PublicTestAddress, bad]), connector);
        var oauth = OAuth(provider);
        var server = Server(listener.Port, allowPrivate);
        var meta = new McpOAuthMetadata(null, $"http://token.test:{listener.Port}/token", null, null);
        var auth = new McpAuthConfig { ClientId = "cid", ClientSecret = "s" };

        var refresh = await Assert.ThrowsAnyAsync<Exception>(() => oauth.RefreshAsync(server, meta, auth, "refresh-token"));
        var token = await Assert.ThrowsAnyAsync<Exception>(() => oauth.ClientCredentialsAsync(server, meta, auth));

        var expected = EgressAddressPolicy.DenyReason(bad, allowPrivate, out _);
        Assert.Equal(expected, EgressTestKit.FindRefusal(refresh)?.Reason);
        Assert.Equal(expected, EgressTestKit.FindRefusal(token)?.Reason);
        Assert.Empty(connector.Requested);
        Assert.Equal(0, listener.Connections);
    }

    [Fact]
    public async Task GrokP0_oauth_discovery_through_the_pinned_client_dials_nothing_on_a_mixed_answer()
    {
        await using var listener = new LoopbackHttpServer();
        var metadata = IPAddress.Parse("169.254.169.254");
        var connector = new ForwardingConnector(listener.Port, EgressTestKit.PublicTestAddress, metadata);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([EgressTestKit.PublicTestAddress, metadata]), connector);
        var oauth = OAuth(provider);
        var server = Server(listener.Port, allowPrivate: true);

        // Fix round 2 (brief item 2): the refusal now propagates from the first probe instead of
        // being turned into "could not discover" after three; it carries no host name.
        var error = await Record.ExceptionAsync(() => oauth.ResolveMetadataAsync(server, new McpAuthConfig()));

        var refusal = EgressTestKit.FindRefusal(error);
        Assert.NotNull(refusal);
        Assert.DoesNotContain(new Uri(server.Url).Host, error!.ToString());
        Assert.Empty(connector.Requested);
        Assert.Equal(0, listener.Connections);
    }

    [Fact]
    public async Task GrokP0_oauth_registration_through_the_pinned_client_refuses_a_mixed_answer()
    {
        await using var listener = new LoopbackHttpServer();
        var mappedLoopback = IPAddress.Parse("::ffff:127.0.0.1");
        var connector = new ForwardingConnector(listener.Port, EgressTestKit.PublicTestAddress, mappedLoopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([EgressTestKit.PublicTestAddress, mappedLoopback]), connector);
        var oauth = OAuth(provider);
        var server = Server(listener.Port, allowPrivate: true);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => oauth.RegisterClientAsync(
            server, $"http://register.test:{listener.Port}/register", "https://app.example/cb"));

        Assert.Equal("loopback", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
        Assert.Equal(0, listener.Connections);
    }

    [Fact]
    public async Task GrokP0_oauth_refresh_dials_only_the_judged_address()
    {
        await using var listener = new LoopbackHttpServer();
        var connector = new ForwardingConnector(listener.Port, EgressTestKit.PublicTestAddress);
        using var provider = EgressTestKit.Provider(new ScriptedResolver([EgressTestKit.PublicTestAddress]), connector);
        var oauth = OAuth(provider);
        var server = Server(listener.Port, allowPrivate: false);
        var meta = new McpOAuthMetadata(null, $"http://token.test:{listener.Port}/token", null, null);

        var error = await Record.ExceptionAsync(() => oauth.RefreshAsync(
            server, meta, new McpAuthConfig { ClientId = "cid", ClientSecret = "s" }, "refresh-token"));

        Assert.Null(EgressTestKit.FindRefusal(error));
        var dialed = Assert.Single(connector.Requested);
        Assert.Equal(EgressTestKit.PublicTestAddress, dialed.Address);
        Assert.Equal(listener.Port, dialed.Port);
        Assert.True(listener.Connections >= 1);
    }

    private static McpOAuthService OAuth(IServiceProvider provider) => new(
        provider.GetRequiredService<IHttpClientFactory>(), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);

    private static McpServer Server(int port, bool allowPrivate) => new()
    {
        McpServerId = Guid.NewGuid(),
        Name = "srv",
        Url = $"http://oauth.test:{port}/mcp",
        AllowPrivateNetwork = allowPrivate,
    };
}
