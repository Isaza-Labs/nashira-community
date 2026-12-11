using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;
using World = nashira_backend.Tests.Security.Integrations.ReloadVisibilityTests;

namespace nashira_backend.Tests.Security.Integrations;

// The reads below the call itself, where a connection's credential and tokens are materialized: the MCP
// connection factory's linked credential, the OAuth token service's reload after it waited its turn, and the
// integration auth applier's linked credential (through the REST executor, the health check and the workflow
// action step). Each runs through its connection as it is now: live, one the caller may see, still linked to
// the credential. Each test hides, deactivates or deletes the connection at a fixed point immediately before
// that read (never by timing), with the real implementation, and has a positive control in which the
// connection stays and the read and the call happen.
public class CredentialReloadTests
{
    private static readonly Guid Low = World.Low;

    // ── fakes ──────────────────────────────────────────────────────────────

    internal sealed class CountingProtector : ISecretProtector
    {
        public int Decrypts;
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext)
        {
            Interlocked.Increment(ref Decrypts);
            return ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
        }
    }

    private sealed class CountingGuard : IUrlGuard
    {
        public int Calls;
        public void EnsureSafe(string url, bool allowPrivate = false) => Interlocked.Increment(ref Calls);
    }

    internal sealed class CountingTokens : IMcpTokenService
    {
        public int Calls;
        public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<string?>("token");
        }
    }

    // A token endpoint that grants every request.
    private sealed class TokenHttp : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(TokenHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"granted-token","expires_in":3600}""", Encoding.UTF8, "application/json"),
                });
            }
        }
    }

    private sealed class NoOAuth : IMcpOAuthService
    {
        public Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string clientId, string? clientSecret)> RegisterClientAsync(McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<McpOAuthTokens> ClientCredentialsAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> ExchangeCodeAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string code, string codeVerifier, string redirectUri,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> RefreshAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public (string verifier, string challenge) GeneratePkce() => throw new NotSupportedException();
        public string GenerateNonce() => throw new NotSupportedException();
    }

    internal sealed class NoIntegrationOAuth : IIntegrationOAuthTokenService
    {
        public Task<string> GetAccessTokenAsync(IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller, CancellationToken ct) =>
            throw new NotSupportedException();
        public void Invalidate(Guid integrationId) { }
    }

    // The change at the Nth next opening of a set in the watched context, and how many decryptions had
    // happened at that moment.
    private sealed class At<T>(SetWatchDb db, Func<AppDbContext> other, string change, CountingProtector protector, int nth = 1)
    {
        public int? DecryptsAtChange { get; private set; }
        public void Arm()
        {
            db.Watch = typeof(T);
            db.At = db.Opened<T>() + nth;
            db.Then = () =>
            {
                if (change != "none") World.Change(other, Low, change);
                DecryptsAtChange = protector.Decrypts;
            };
        }
    }

    private static async Task SetMcpAuthAsync(World.McpWorld world, string authType, byte[]? config = null, bool keepCredential = true)
    {
        await using var db = world.Other();
        var row = await db.McpServers.SingleAsync(s => s.McpServerId == Low);
        row.AuthType = authType;
        if (config is not null) row.AuthConfigEncrypted = config;
        if (!keepCredential) row.AuthCredentialId = null;
        await db.SaveChangesAsync();
    }

    // ── the MCP connection factory's linked credential ─────────────────────

    [Theory]
    [InlineData("none", true)]
    [InlineData("hide", true)]
    [InlineData("deactivate", true)]
    [InlineData("delete", true)]
    [InlineData("none", false)]
    [InlineData("deactivate", false)]
    [InlineData("delete", false)]
    public async Task The_mcp_connection_reads_its_linked_credential_only_while_the_server_is_still_there_for_the_caller(string change, bool scoped)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        await SetMcpAuthAsync(world, McpServer.AuthBearer);
        var server = await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low);
        var (protector, guard, tokens) = (new CountingProtector(), new CountingGuard(), new CountingTokens());
        var factory = new McpConnectionFactory(protector, guard, tokens, world.Db, NullLogger<McpConnectionFactory>.Instance);
        var at = new At<Credential>(world.Db, world.Other, change, protector);
        at.Arm();
        var scope = scoped ? new McpCallScope(Low, "srv", world.Me) : null;

        if (change == "none")
        {
            var connection = await factory.CreateAsync(server, scope, default);
            Assert.True(world.Db.Fired);
            Assert.StartsWith("Bearer ", connection.Headers["Authorization"]);
            Assert.True(protector.Decrypts > 0);
            Assert.Equal(1, guard.Calls);
            return;
        }
        await Assert.ThrowsAsync<ConnectionGoneException>(() => factory.CreateAsync(server, scope, default));

        Assert.True(world.Db.Fired);
        // Nothing about the credential (or the server's own stored material) was decrypted, no address was
        // checked and no token was asked for.
        Assert.Equal(0, protector.Decrypts);
        Assert.Equal(0, guard.Calls);
        Assert.Equal(0, tokens.Calls);
    }

    // ── the OAuth token service's reload after the wait ────────────────────

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task An_oauth_token_is_granted_only_while_the_server_is_still_there_for_the_caller_when_it_is_reread_after_the_wait(string change)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        var protector = new CountingProtector();
        // An expired grant: the token service has to take its turn, re-read the server and grant again.
        var config = McpAuthConfigCodec.Encrypt(new McpAuthConfig
        {
            TokenUrl = "https://auth.example.test/token", ClientId = "client", ClientSecret = "client-secret",
            AccessToken = "expired", ExpiresAt = DateTime.UtcNow.AddHours(-1),
        }, protector);
        await SetMcpAuthAsync(world, McpServer.AuthOAuthClientCredentials, config, keepCredential: false);
        var server = await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low);
        var http = new TokenHttp();
        var services = new ServiceCollection();
        services.AddScoped<AppDbContext>(_ => world.Db);
        await using var provider = services.BuildServiceProvider();
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(), protector, new CountingGuard(), http, new NoOAuth(),
            NullLogger<McpTokenService>.Instance);
        // The re-read is the token service's only read of the server, after it took its turn.
        var at = new At<McpServer>(world.Db, world.Other, change, protector);
        at.Arm();
        var scope = new McpCallScope(Low, "srv", world.Me);

        if (change == "none")
        {
            Assert.Equal("granted-token", await tokens.GetValidAccessTokenAsync(server, scope, default));
            Assert.True(world.Db.Fired);
            Assert.Equal(1, http.Requests);
            return;
        }
        await Assert.ThrowsAsync<ConnectionGoneException>(() => tokens.GetValidAccessTokenAsync(server, scope, default));

        Assert.True(world.Db.Fired);
        // Only the caller's own copy was decrypted, before the wait; nothing after it, and nothing was granted or stored.
        Assert.Equal(1, at.DecryptsAtChange);
        Assert.Equal(at.DecryptsAtChange, protector.Decrypts);
        Assert.Equal(0, http.Requests);
        await using var check = world.Other();
        if (await check.McpServers.AsNoTracking().SingleOrDefaultAsync(s => s.McpServerId == Low) is { } stored)
            Assert.Equal(config, stored.AuthConfigEncrypted);
    }

    // ── the whole gated MCP call, with the real client, factory and token service ──

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task A_gated_mcp_call_whose_server_goes_away_before_its_credential_is_read_is_a_missing_server(string change)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        await SetMcpAuthAsync(world, McpServer.AuthBearer);
        var (protector, guard, tokens, http) = (new CountingProtector(), new CountingGuard(), new CountingTokens(), new World.OkHttp());
        var factory = new McpConnectionFactory(protector, guard, tokens, world.Db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(factory, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(5));
        var service = new McpServerService(world.Db, client, NullLogger<McpServerService>.Instance);
        var args = JsonSerializer.SerializeToElement(new { });
        var unknown = await service.CallGatedAsync(new McpCallScope(Guid.NewGuid(), "srv", world.Me), "list_vms", args, default);
        Assert.Null(unknown);
        var at = new At<Credential>(world.Db, world.Other, change, protector);
        at.Arm();

        if (change == "none")
        {
            // The credential is read and the request goes upstream (the stub there is not an MCP server, so the
            // call itself fails afterwards).
            await Record.ExceptionAsync(() => service.CallGatedAsync(new McpCallScope(Low, "srv", world.Me), "list_vms", args, default));
            Assert.True(world.Db.Fired);
            Assert.True(protector.Decrypts > 0);
            Assert.True(http.Requests > 0);
            return;
        }
        var result = await service.CallGatedAsync(new McpCallScope(Low, "srv", world.Me), "list_vms", args, default);

        Assert.True(world.Db.Fired);
        Assert.Equal(unknown, result);
        Assert.Equal(0, protector.Decrypts);
        Assert.Equal(0, guard.Calls);
        Assert.Equal(0, http.Requests);
    }

    // ── the integration auth applier's linked credential ──────────────────

    private static IntegrationAuthApplier Applier(AppDbContext db, ICurrentUser me, CountingProtector protector) =>
        new(new World.CountingSecrets(), new NoIntegrationOAuth(), db, protector, me, NullLogger<IntegrationAuthApplier>.Instance);

    private static RestOperationExecutor Executor(AppDbContext db, ICurrentUser me, IApiSpecIndex index, World.OkHttp http, IIntegrationAuthApplier auth) =>
        new(db, index, new World.CountingSecrets(), new Mapping.AllowAllGuard(), me, http, auth, new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance);

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_rest_executor_applies_an_integrations_linked_credential_only_while_it_is_still_there_for_the_caller(string change)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var empty = await World.ApiWorldAsync(withIntegration: false);
        await using var _empty = empty.Db;
        var unknown = await Executor(empty.Db, empty.Me, empty.Index, new World.OkHttp(), Applier(empty.Db, empty.Me, new CountingProtector()))
            .ExecuteAsync("get_status", World.EmptyObject, World.EmptyObject, World.JsonNull, default);
        var (protector, http) = (new CountingProtector(), new World.OkHttp());
        // The applier's credential read is the run's only read of credentials.
        var at = new At<Credential>(world.Db, world.Other, change, protector);
        at.Arm();

        var result = await Executor(world.Db, world.Me, world.Index, http, Applier(world.Db, world.Me, protector))
            .ExecuteAsync("get_status", World.EmptyObject, World.EmptyObject, World.JsonNull, default);

        Assert.True(world.Db.Fired);
        if (change == "none")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, protector.Decrypts);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.Equal(unknown.Error, result.Error);
        Assert.Equal(unknown.ErrorCode, result.ErrorCode);
        Assert.Equal(unknown.StatusCode, result.StatusCode);
        Assert.Equal(unknown.Success, result.Success);
        Assert.Equal(unknown.TargetMissing, result.TargetMissing);
        Assert.Equal(0, protector.Decrypts);
        Assert.Equal(0, http.Requests);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task A_health_check_applies_an_integrations_linked_credential_only_while_it_is_still_there_for_the_caller(string change)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var integration = await world.Db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == Low);
        var (protector, http) = (new CountingProtector(), new World.OkHttp());
        var checker = new IntegrationHealthChecker(Applier(world.Db, world.Me, protector), new World.CountingSecrets(), new Mapping.AllowAllGuard(), http,
            NullLogger<IntegrationHealthChecker>.Instance);
        var at = new At<Credential>(world.Db, world.Other, change, protector);
        at.Arm();

        if (change == "none")
        {
            var health = await checker.CheckAsync(integration, default);
            Assert.Equal(IntegrationEntity.StatusHealthy, health.Status);
            Assert.Equal(1, protector.Decrypts);
            Assert.Equal(1, http.Requests);
            return;
        }
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => checker.CheckAsync(integration, default));

        Assert.True(world.Db.Fired);
        // The answer the health endpoint gives for an integration that does not exist.
        Assert.Equal("integration not found", missing.Message);
        Assert.Equal("not_found", missing.Code);
        Assert.Equal(0, protector.Decrypts);
        Assert.Equal(0, http.Requests);
    }

    // A legacy integration's action step (no hub connection, so no gate): deactivated or deleted just before its
    // credential is read, it answers as an integration that does not exist.
    [Theory]
    [InlineData("none")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task A_workflow_action_step_applies_an_integrations_linked_credential_only_while_it_is_still_there(string change)
    {
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        var (emptyDb, _) = SetWatchDb.Create();
        await using var _empty = emptyDb;
        var me = EnforcementTestKit.NewUser("operator");
        db.Credentials.Add(new Credential
        {
            CredentialId = World.CredentialId, Name = "legacy-cred", Type = "token", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3], IsActive = true,
        });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Low, Name = "legacy-api", Slug = "legacy-api", Type = "generic", BaseUrl = "https://legacy.example.test",
            IsActive = true, Enabled = true, AuthCredentialId = World.CredentialId, AuthConfig = """{"method":"bearer"}""",
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get_status", Method = "GET", Path = "/status", Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        IntegrationActionSnippetHandler Step(AppDbContext d, CountingProtector p, World.OkHttp h) =>
            new(d, Applier(d, me, p), new World.CountingSecrets(), new Mapping.AllowAllGuard(), h, NullLogger<IntegrationActionSnippetHandler>.Instance);
        var request = World.Step("integration_action", new { integration = "legacy-api", action = "get_status" });
        var unknown = await Step(emptyDb, new CountingProtector(), new World.OkHttp()).ExecuteAsync(request, default);
        var (protector, http) = (new CountingProtector(), new World.OkHttp());
        var at = new At<Credential>(db, other, change, protector);
        at.Arm();

        var step = await Step(db, protector, http).ExecuteAsync(request, default);

        Assert.True(db.Fired);
        if (change == "none")
        {
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, protector.Decrypts);
            Assert.Equal(1, http.Requests);
            return;
        }
        World.SameAnswer(unknown, step);
        Assert.Equal(0, protector.Decrypts);
        Assert.Equal(0, http.Requests);
    }
}
