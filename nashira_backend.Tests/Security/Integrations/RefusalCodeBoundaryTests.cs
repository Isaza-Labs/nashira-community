using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// A refusal by policy keeps its code across every boundary it crosses, so a consumer can tell it
// from any other failure: the MCP and integration health results and their controller responses,
// the notification result, its controller responses and the Slack step. A failure that is not a
// refusal keeps a null code (and the Slack step its delivery_failed). And the MCP OAuth flow never
// marks a server needs_authorization for a refusal, nor returns text that could carry a URL.
public class RefusalCodeBoundaryTests
{
    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"refusal-code-{Guid.NewGuid()}").Options);

    // The real pinned clients; every lookup answers loopback, so every request is refused at connect.
    private sealed class RefusingClients : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        public ScriptedResolver Resolver { get; } = new([IPAddress.Loopback]);
        public RefusingClients() => _provider = EgressTestKit.Provider(Resolver, new ForwardingConnector(1));
        public HttpClient CreateClient(string name)
        {
            var policy = name.EndsWith(EgressClients.PrivateSuffix, StringComparison.Ordinal) ? EgressPolicy.Private : EgressPolicy.Public;
            var pinned = GuardedHttpClients.CreatePinnedHandler(_provider, policy, insecure: name.Contains("insecure", StringComparison.Ordinal));
            return new HttpClient(new RejectRedirectHandler(_provider.GetRequiredService<IUrlGuard>()) { InnerHandler = pinned });
        }
        public void Dispose() => _provider.Dispose();
    }

    // Answers every request with a fixed status (no redirect).
    private sealed class StatusClients(HttpStatusCode status) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Answer(status));
        private sealed class Answer(HttpStatusCode status) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("bad payload") });
        }
    }

    private static JsonElement Body(ActionResult<object> result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result.Result).Value);

    // ── MCP health ─────────────────────────────────────────────────────────

    private static McpServerService Mcp(AppDbContext db, IHttpClientFactory http)
    {
        var protector = new PlainProtector();
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(http, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(scopes, protector, new PermissiveGuard(), http, oauth, NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, new PermissiveGuard(), tokens, db, NullLogger<McpConnectionFactory>.Instance);
        return new McpServerService(db, new McpClient(connections, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(20)),
            NullLogger<McpServerService>.Instance);
    }

    [Fact]
    public async Task An_mcp_health_refusal_keeps_its_code_through_the_service_and_the_controller()
    {
        await using var db = NewDb();
        var id = Guid.NewGuid();
        db.McpServers.Add(new McpServer { McpServerId = id, Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true });
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var service = Mcp(db, clients);

        var health = await service.CheckAsync(id, CancellationToken.None);
        Assert.Equal(EgressRefusedException.Code, health.ErrorCode);

        var response = (await new McpServerController(db, new HardeningTestUser(), new PlainProtector(), service, null!).Check(id, default)).Value!;
        Assert.Equal(EgressRefusedException.Code, response.ErrorCode);
        Assert.Equal(EgressRefusedException.FinalMessage, response.Error);
    }

    // ── integration health ─────────────────────────────────────────────────

    private static async Task<(AppDbContext Db, IntegrationEntity Row)> Integration()
    {
        var db = NewDb();
        var row = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = "https://api.example.test", IsActive = true, Enabled = true,
        };
        db.Integrations.Add(row);
        await db.SaveChangesAsync();
        return (db, row);
    }

    [Fact]
    public async Task An_integration_health_refusal_keeps_its_code_through_the_checker_and_the_controller()
    {
        var (db, row) = await Integration();
        await using var _ = db;
        using var clients = new RefusingClients();
        var checker = new IntegrationHealthChecker(new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<IntegrationHealthChecker>.Instance);

        Assert.Equal(EgressRefusedException.Code, (await checker.CheckAsync(row, CancellationToken.None)).ErrorCode);

        var response = (await new IntegrationController(db, new HardeningTestUser(), checker, null!, null!, null!, null!).Check(row.IntegrationId, default)).Value!;
        Assert.Equal(EgressRefusedException.Code, response.ErrorCode);
        Assert.Equal(EgressRefusedException.FinalMessage, response.Error);
    }

    [Fact]
    public async Task A_health_failure_that_is_not_a_refusal_has_no_code()
    {
        var (db, row) = await Integration();
        await using var _ = db;
        var checker = new IntegrationHealthChecker(new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            new StatusClients(HttpStatusCode.ServiceUnavailable), NullLogger<IntegrationHealthChecker>.Instance);

        var health = await checker.CheckAsync(row, CancellationToken.None);

        Assert.Equal("HTTP 503", health.Error);
        Assert.Null(health.ErrorCode);
    }

    // ── notifications ──────────────────────────────────────────────────────

    private static async Task<(AppDbContext Db, Guid Id, PlainProtector Protector)> Channel(string kind = NotificationChannel.KindWebhook)
    {
        var protector = new PlainProtector();
        var db = NewDb();
        var id = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = id, Name = "ops-hook", Slug = "ops-hook", Kind = kind,
            WebhookUrlEncrypted = protector.Encrypt("https://hooks.example.test/secret-token"), Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        return (db, id, protector);
    }

    [Fact]
    public async Task A_notification_refusal_keeps_its_code_through_the_dispatcher_and_both_controller_actions()
    {
        var (db, id, protector) = await Channel();
        await using var _ = db;
        using var clients = new RefusingClients();
        var dispatcher = new NotificationDispatcher(db, protector, new Mapping.AllowAllGuard(), clients, NullLogger<NotificationDispatcher>.Instance);

        Assert.Equal(EgressRefusedException.Code, (await dispatcher.SendAsync(id, "hello", null, CancellationToken.None)).ErrorCode);

        var controller = new NotificationChannelController(db, new HardeningTestUser(), protector, dispatcher);
        var sent = Body(await controller.Send(id, new SendNotificationRequest { Text = "hello" }, default));
        Assert.Equal(EgressRefusedException.Code, sent.GetProperty("error_code").GetString());
        var checkedNow = Body(await controller.Check(id, default));
        Assert.Equal(EgressRefusedException.Code, checkedNow.GetProperty("error_code").GetString());
    }

    private static SlackMessageSnippetHandler Slack(AppDbContext db, INotificationDispatcher dispatcher, PlainProtector protector) =>
        new(db, dispatcher, null!, protector, NullLogger<SlackMessageSnippetHandler>.Instance);

    private static SnippetRequest SlackRequest() =>
        Mapping.Request(Snippet.TypeSlackMessage, new { channel = "#ops", text = "hello", via = "ops-hook" });

    [Fact]
    public async Task The_slack_step_reports_a_refusal_with_its_code_not_as_a_failed_delivery()
    {
        var (db, _, protector) = await Channel(NotificationChannel.KindSlack);
        await using var _db = db;
        using var clients = new RefusingClients();
        var dispatcher = new NotificationDispatcher(db, protector, new Mapping.AllowAllGuard(), clients, NullLogger<NotificationDispatcher>.Instance);

        var result = await Slack(db, dispatcher, protector).ExecuteAsync(SlackRequest(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.Retryable);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(EgressRefusedException.Code, result.Output.GetProperty("error_code").GetString());
    }

    [Fact]
    public async Task The_slack_step_still_reports_another_failure_as_a_failed_delivery()
    {
        var (db, _, protector) = await Channel(NotificationChannel.KindSlack);
        await using var _db = db;
        var dispatcher = new NotificationDispatcher(db, protector, new Mapping.AllowAllGuard(), new StatusClients(HttpStatusCode.BadRequest),
            NullLogger<NotificationDispatcher>.Instance);

        var result = await Slack(db, dispatcher, protector).ExecuteAsync(SlackRequest(), CancellationToken.None);

        Assert.Equal("delivery_failed", result.ErrorCode);
        Assert.Equal(JsonValueKind.Null, result.Output.GetProperty("error_code").ValueKind);
    }

    // ── MCP OAuth flow ─────────────────────────────────────────────────────

    private static McpServer OAuthServer(McpAuthConfig auth) => new()
    {
        McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
        AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
        AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, new PlainProtector()),
    };

    private static McpOAuthFlowService Flow(AppDbContext db, IMcpOAuthService oauth, IDataProtectionProvider? dp = null) =>
        new(db, oauth, new PlainProtector(), dp ?? new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(),
            NullLogger<McpOAuthFlowService>.Instance);

    [Fact]
    public async Task A_code_exchange_answered_with_a_redirect_does_not_mark_needs_authorization()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig
        {
            ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
            CodeVerifier = "verifier", StateNonce = "nonce", RedirectUri = "https://app.example.test/callback",
                PendingInitiatedBy = OAuthInitiator.AdminId,
        });
        OAuthInitiator.Bind(server, new PlainProtector());
        OAuthInitiator.AddAdmin(db);
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var redirects = new Mapping.RedirectingFactory();
        var dp = new EphemeralDataProtectionProvider();
        var state = dp.CreateProtector("nashira.mcp.oauth-state").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(new { s = server.McpServerId.ToString(), n = "nonce" }), TimeSpan.FromMinutes(5));
        var oauth = new McpOAuthService(redirects, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);

        var url = await Flow(db, oauth, dp).HandleCallbackAsync(server.McpServerId, "code", state, null, "https://app.example.test/callback", default);

        Assert.EndsWith("mcp_error=" + RedirectRefusedException.Code, url);
        Assert.Equal(1, redirects.Requests);
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }

    // An OAuth service double whose discovery or registration fails the way the test says.
    private sealed class FailingOAuth(Exception? discovery = null, Exception? registration = null) : IMcpOAuthService
    {
        public Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default) =>
            discovery is not null ? Task.FromException<McpOAuthMetadata>(discovery)
                : Task.FromResult(new McpOAuthMetadata("https://as.example.test/authorize", "https://as.example.test/token",
                    "https://as.example.test/register", []));
        public Task<(string clientId, string? clientSecret)> RegisterClientAsync(McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default) =>
            Task.FromException<(string, string?)>(registration ?? new InvalidOperationException("unused"));
        public Task<McpOAuthTokens> ClientCredentialsAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> ExchangeCodeAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string code, string codeVerifier, string redirectUri, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> RefreshAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public (string verifier, string challenge) GeneratePkce() => ("v", "c");
        public string GenerateNonce() => "n";
    }

    private const string LeakyText = "Connection refused (secret-as.internal.example:8443) https://secret-as.internal.example/token";

    [Theory]
    [InlineData("discovery")]
    [InlineData("registration")]
    public async Task Authorize_start_returns_fixed_text_for_an_unexpected_failure(string stage)
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var leak = new HttpRequestException(LeakyText);
        var oauth = stage == "discovery" ? new FailingOAuth(discovery: leak) : new FailingOAuth(registration: leak);

        var result = await Flow(db, oauth).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.NotNull(result.Error);
        Assert.DoesNotContain("secret-as", result.Error);
        Assert.DoesNotContain("8443", result.Error);
        Assert.Matches($"^OAuth {stage} failed \\(reference [0-9a-f]{{12}}\\); see the server log$", result.Error);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public async Task Authorize_start_passes_on_the_oauth_services_own_fixed_text()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var oauth = new FailingOAuth(registration: new McpOAuthFailedException("dynamic client registration failed (HTTP 400, error=invalid_client_metadata)"));

        var result = await Flow(db, oauth).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.Equal("dynamic client registration failed (HTTP 400, error=invalid_client_metadata)", result.Error);
    }

    [Fact]
    public async Task Authorize_start_names_the_registration_stage_once_when_the_oauth_service_text_does_not()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var oauth = new FailingOAuth(registration: new McpOAuthFailedException("registration response had no client_id."));

        var result = await Flow(db, oauth).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.Equal("dynamic client registration failed: registration response had no client_id.", result.Error);
    }

    [Fact]
    public async Task Authorize_start_reports_a_redirected_discovery_with_the_redirect_code()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var oauth = new McpOAuthService(new Mapping.RedirectingFactory(), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);

        var result = await Flow(db, oauth).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain(Mapping.LocationToken, result.Error);
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }
}
