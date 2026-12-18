using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: the MCP OAuth requests (metadata discovery, dynamic client registration, token,
// refresh) and the MCP transport itself go through the pinned clients, under the server's own
// network policy. They used to share one unpinned client whatever AllowPrivateNetwork said.
public class OAuthClientPinningTests
{
    [Theory]
    [InlineData(false, false, "mcp")]
    [InlineData(false, true, "mcp+private")]
    [InlineData(true, false, "mcp-insecure")]
    [InlineData(true, true, "mcp-insecure+private")]
    public void The_mcp_client_name_follows_tls_and_network_policy(bool skipVerify, bool allowPrivate, string expected)
        => Assert.Equal(expected, McpHttpClients.For(skipVerify, allowPrivate));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oauth_metadata_registration_token_and_refresh_use_the_policy_client(bool allowPrivate)
    {
        var factory = new JsonFactory();
        var oauth = new McpOAuthService(factory, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp",
            AllowPrivateNetwork = allowPrivate,
        };
        var auth = new McpAuthConfig { ClientId = "cid" };

        var meta = await oauth.ResolveMetadataAsync(server, auth);
        await oauth.RegisterClientAsync(server, "https://as.example.test/register", "https://backend/cb");
        await oauth.ClientCredentialsAsync(server, meta, auth);
        await oauth.RefreshAsync(server, meta, auth, "refresh-token");

        var expected = McpHttpClients.For(false, allowPrivate);
        Assert.NotEmpty(factory.Names);
        Assert.All(factory.Names, n => Assert.Equal(expected, n));
    }

    // The client-credentials grant that McpTokenService runs itself (not through McpOAuthService).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_token_service_client_credentials_grant_uses_the_policy_client(bool allowPrivate)
    {
        var protector = new PassthroughProtector();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"mcp-token-{Guid.NewGuid()}").Options);
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true,
            Enabled = true, AllowPrivateNetwork = allowPrivate, AuthType = McpServer.AuthOAuthClientCredentials,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(
                new McpAuthConfig { ClientId = "cid", ClientSecret = "secret", TokenUrl = "https://as.example.test/token" },
                protector),
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var factory = new JsonFactory();
        var tokens = new McpTokenService(
            scopes, protector, new PermissiveGuard(), factory,
            new McpOAuthService(factory, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance),
            NullLogger<McpTokenService>.Instance);

        var token = await tokens.GetValidAccessTokenAsync(server, CancellationToken.None);

        Assert.Equal("at", token);
        Assert.Equal([McpHttpClients.For(false, allowPrivate)], factory.Names);
    }

    private sealed class PassthroughProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    // End to end through the real registration: a token endpoint that rebinds to loopback after the
    // pre-check is refused by the MCP client the OAuth service uses.
    [Fact]
    public async Task A_rebinding_token_endpoint_is_refused_by_the_pinned_mcp_client()
    {
        await using var listener = new LoopbackHttpServer();
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        var connector = new ForwardingConnector(listener.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var oauth = new McpOAuthService(
            provider.GetRequiredService<IHttpClientFactory>(), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp" };
        var meta = new McpOAuthMetadata("https://as.test/authorize", $"http://as.test:{listener.Port}/token", null, null);

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => oauth.ClientCredentialsAsync(server, meta, new McpAuthConfig { ClientId = "cid", ClientSecret = "s" }));

        Assert.NotNull(EgressTestKit.FindRefusal(error));
        Assert.Empty(connector.Requested);
        Assert.Equal(0, listener.Connections);
    }

    // The authorization-code exchange and the integration OAuth token
    // request, end to end through the real pinned clients, against an endpoint that resolves to loopback.
    [Fact]
    public async Task The_code_exchange_is_refused_by_the_pinned_mcp_client()
    {
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        var connector = new ForwardingConnector(1);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var oauth = new McpOAuthService(provider.GetRequiredService<IHttpClientFactory>(), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", AllowPrivateNetwork = true };
        var meta = new McpOAuthMetadata("https://as.test/authorize", "https://as.test/token", null, null);

        var error = await Record.ExceptionAsync(() => oauth.ExchangeCodeAsync(
            server, meta, new McpAuthConfig { ClientId = "cid" }, "code", "verifier", "https://backend/cb"));

        Assert.Equal("loopback", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
    }

    [Fact]
    public async Task The_integration_oauth_token_request_is_refused_by_the_pinned_integration_client()
    {
        var resolver = new ScriptedResolver([IPAddress.Parse("169.254.169.254")]);
        var connector = new ForwardingConnector(1);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var services = new ServiceCollection();
        services.AddSingleton<Services.Ai.Secrets.ISecretResolver>(new RedirectRefusalMappingTests.PassthroughSecrets());
        using var scopes = services.BuildServiceProvider();
        var tokens = new IntegrationOAuthTokenService(
            scopes.GetRequiredService<IServiceScopeFactory>(), new PermissiveGuard(),
            provider.GetRequiredService<IHttpClientFactory>(), NullLogger<IntegrationOAuthTokenService>.Instance);
        var integration = new Data.Models.Integration
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = "https://api.example.test", AllowPrivateNetwork = true, VerifySsl = true,
        };

        var error = await Record.ExceptionAsync(() => tokens.GetAccessTokenAsync(integration, new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials,
            TokenUrl = "https://as.example.test/token", ClientId = "cid", ClientSecret = "secret",
        }, new HardeningTestUser(authenticated: false), default));

        Assert.Equal("link-local address", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
    }

    private sealed class JsonFactory : IHttpClientFactory
    {
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            lock (Names) Names.Add(name);
            return new HttpClient(new JsonHandler());
        }
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.Contains("oauth-protected-resource")
                ? """{"authorization_servers":["https://as.example.test"]}"""
                : path.Contains("oauth-authorization-server") || path.Contains("openid-configuration")
                    ? """{"issuer":"https://as.example.test","authorization_endpoint":"https://as.example.test/authorize","token_endpoint":"https://as.example.test/token","registration_endpoint":"https://as.example.test/register"}"""
                    : path.EndsWith("/register")
                        ? """{"client_id":"registered"}"""
                        : """{"access_token":"at","token_type":"Bearer","expires_in":3600}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
