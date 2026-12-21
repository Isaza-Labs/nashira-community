using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    [InlineData("none", true)]
    [InlineData("hide", true)]
    [InlineData("deactivate", true)]
    [InlineData("delete", true)]
    [InlineData("none", false)]
    [InlineData("hide", false)]
    [InlineData("deactivate", false)]
    [InlineData("delete", false)]
    public async Task The_rest_executor_applies_an_integrations_linked_credential_only_while_it_is_still_there_for_the_caller(string change, bool inlineToken)
    {
        // Both fixture modes. With an inline token the linked credential is overridden (R4-SF4): its row is still read
        // (and a change just before that read still answers as a missing integration), but it is never decrypted.
        // Without one the credential supplies the token that is sent: unchanged, it is decrypted once and applied.
        var world = await World.ApiWorldAsync(inlineToken: inlineToken);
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
            .ExecuteGatedAsync(World.Checked(world), "get_status", World.EmptyObject, World.EmptyObject, World.JsonNull, null, default);

        Assert.True(world.Db.Fired);
        if (change == "none")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(inlineToken ? 0 : 1, protector.Decrypts);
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
    [InlineData("none", true)]
    [InlineData("hide", true)]
    [InlineData("deactivate", true)]
    [InlineData("delete", true)]
    [InlineData("none", false)]
    [InlineData("hide", false)]
    [InlineData("deactivate", false)]
    [InlineData("delete", false)]
    public async Task A_health_check_applies_an_integrations_linked_credential_only_while_it_is_still_there_for_the_caller(string change, bool inlineToken)
    {
        // Both fixture modes. With an inline token the linked credential is overridden (R4-SF4): its row is still read
        // (and a change just before that read still answers as a missing integration), but it is never decrypted.
        // Without one the credential supplies the token that is sent: unchanged, it is decrypted once and applied.
        var world = await World.ApiWorldAsync(inlineToken: inlineToken);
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
            Assert.True(world.Db.Fired);
            Assert.Equal(inlineToken ? 0 : 1, protector.Decrypts);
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

    // ── an OAuth server whose token cannot be refreshed ─────────────────────

    private const string RefreshSecret = "refresh-value-kept-private";

    // The token endpoint: grants, answers 503 (echoing the refresh token in its error text), or fails in transport.
    private sealed class RefreshHttp(string mode) : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this, mode));
        private sealed class Handler(RefreshHttp owner, string mode) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                return mode switch
                {
                    "ok" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"access_token":"fresh-access","expires_in":3600}""", Encoding.UTF8, "application/json"),
                    }),
                    "5xx" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent($$"""{"error":"temporarily_unavailable","error_description":"refresh {{RefreshSecret}} not accepted"}""",
                            Encoding.UTF8, "application/json"),
                    }),
                    _ => throw new HttpRequestException($"connection reset while sending {RefreshSecret}"),
                };
            }
        }
    }

    // Every line logged by the services under test, with the exception passed to the logger.
    private sealed class Logs
    {
        public readonly List<string> Lines = [];
        public ILogger<T> For<T>() => new Sink<T>(this);
        private sealed class Sink<T>(Logs owner) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines) owner.Lines.Add(formatter(state, exception) + " " + exception);
            }
        }
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("5xx")]
    [InlineData("throw")]
    public async Task An_oauth_server_whose_token_cannot_be_refreshed_is_never_called_without_a_bearer(string refresh)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        var protector = new CountingProtector();
        var config = McpAuthConfigCodec.Encrypt(new McpAuthConfig
        {
            TokenUrl = "https://auth.example.test/token", ClientId = "client", AccessToken = "expired-access",
            ExpiresAt = DateTime.UtcNow.AddHours(-1), RefreshToken = RefreshSecret,
        }, protector);
        await SetMcpAuthAsync(world, McpServer.AuthOAuthAuthorizationCode, config, keepCredential: false);
        var (tokenHttp, mcpHttp, logs) = (new RefreshHttp(refresh), new World.OkHttp(), new Logs());
        var services = new ServiceCollection();
        services.AddScoped<AppDbContext>(_ => world.Db);
        await using var provider = services.BuildServiceProvider();
        var oauth = new McpOAuthService(tokenHttp, new CountingGuard(), logs.For<McpOAuthService>());
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(), protector, new CountingGuard(), tokenHttp, oauth,
            logs.For<McpTokenService>());
        var factory = new McpConnectionFactory(protector, new CountingGuard(), tokens, world.Db, logs.For<McpConnectionFactory>());
        var client = new McpClient(factory, mcpHttp, NullLoggerFactory.Instance, TimeSpan.FromSeconds(5));
        var service = new McpServerService(world.Db, client, logs.For<McpServerService>());
        var handler = new nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler(world.Db, world.Me, service,
            logs.For<nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler>());

        var output = await handler.ExecuteGatedOnServerAsync(Low,
            JsonSerializer.SerializeToElement(new { server = "srv", tool = "list_vms", arguments = new { } }), default);

        Assert.Equal(1, tokenHttp.Requests);
        if (refresh == "ok")
        {
            // With a token the request goes upstream (the stub there is not an MCP server, so the call fails afterwards).
            Assert.True(mcpHttp.Requests > 0);
            return;
        }
        // Nothing went to the MCP server, with or without a bearer.
        Assert.Equal(0, mcpHttp.Requests);
        Assert.NotNull(output);
        Assert.Equal(McpAuthUnavailableException.FailureCode, output.Value.GetProperty("error_code").GetString());
        Assert.Equal(new McpAuthUnavailableException().Message, output.Value.GetProperty("error").GetString());
        await using var check = world.Other();
        Assert.Equal(McpServer.StatusNeedsAuthorization, (await check.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low)).Status);
        var seen = output.Value.GetRawText() + "\n" + string.Join("\n", logs.Lines);
        Assert.DoesNotContain(RefreshSecret, seen);
        Assert.DoesNotContain("expired-access", seen);
    }

    // The token service itself: a refresh that fails is a typed, final failure (never "no token"), and what the token
    // endpoint said is not logged.
    [Theory]
    [InlineData("5xx")]
    [InlineData("throw")]
    public async Task The_token_service_fails_closed_when_the_refresh_fails(string refresh)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        var protector = new CountingProtector();
        var config = McpAuthConfigCodec.Encrypt(new McpAuthConfig
        {
            TokenUrl = "https://auth.example.test/token", ClientId = "client", AccessToken = "expired-access",
            ExpiresAt = DateTime.UtcNow.AddHours(-1), RefreshToken = RefreshSecret,
        }, protector);
        await SetMcpAuthAsync(world, McpServer.AuthOAuthAuthorizationCode, config, keepCredential: false);
        var server = await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low);
        var (tokenHttp, logs) = (new RefreshHttp(refresh), new Logs());
        var services = new ServiceCollection();
        services.AddScoped<AppDbContext>(_ => world.Db);
        await using var provider = services.BuildServiceProvider();
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(), protector, new CountingGuard(), tokenHttp,
            new McpOAuthService(tokenHttp, new CountingGuard(), logs.For<McpOAuthService>()), logs.For<McpTokenService>());

        var failure = await Assert.ThrowsAsync<McpAuthUnavailableException>(() =>
            tokens.GetValidAccessTokenAsync(server, new McpCallScope(Low, "srv", world.Me), default));

        Assert.Equal(1, tokenHttp.Requests);
        Assert.DoesNotContain(RefreshSecret, failure.Message + string.Join("\n", logs.Lines));
    }

    // The connection factory itself never builds an OAuth server's connection without a bearer.
    [Theory]
    [InlineData(McpServer.AuthOAuthAuthorizationCode)]
    [InlineData(McpServer.AuthOAuthClientCredentials)]
    public async Task The_connection_factory_refuses_an_oauth_server_with_no_token(string authType)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        await SetMcpAuthAsync(world, authType, keepCredential: false);
        var server = await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low);
        var factory = new McpConnectionFactory(new CountingProtector(), new CountingGuard(), new NoTokens(), world.Db, NullLogger<McpConnectionFactory>.Instance);

        await Assert.ThrowsAsync<McpAuthUnavailableException>(() => factory.CreateAsync(server, new McpCallScope(Low, "srv", world.Me), default));
    }

    // ── the refusal survives a workflow step that withholds its output ─────

    private sealed class Handlers(params ISnippetHandler[] handlers) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => handlers.Select(h => h.Type).ToList();
        public ISnippetHandler? Resolve(string type, IServiceProvider scope) =>
            handlers.FirstOrDefault(h => string.Equals(h.Type, type, StringComparison.OrdinalIgnoreCase));
    }

    // A step that answers as given: upstream text in its output, error and code.
    private sealed class Canned(string type, SnippetResult result) : ISnippetHandler
    {
        public string Type => type;
        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct) => Task.FromResult(result);
    }

    // Through the outer workflow executor, every step with redact_output: the mcp_call step on an OAuth server whose token
    // cannot be refreshed keeps the fixed refusal code (nothing was sent to the server, and nothing the token endpoint
    // said is shown); a step that succeeds still shows only the redaction, and an upstream failure code is still replaced.
    [Fact]
    public async Task A_withheld_mcp_step_keeps_the_authorization_refusal_code()
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        var protector = new CountingProtector();
        var config = McpAuthConfigCodec.Encrypt(new McpAuthConfig
        {
            TokenUrl = "https://auth.example.test/token", ClientId = "client", AccessToken = "expired-access",
            ExpiresAt = DateTime.UtcNow.AddHours(-1), RefreshToken = RefreshSecret,
        }, protector);
        await SetMcpAuthAsync(world, McpServer.AuthOAuthAuthorizationCode, config, keepCredential: false);
        var (tokenHttp, mcpHttp, logs) = (new RefreshHttp("5xx"), new World.OkHttp(), new Logs());
        var services = new ServiceCollection();
        // The token service's own scope gets its own context, as in the app (the workflow keeps using world.Db).
        services.AddScoped<AppDbContext>(_ => world.Other());
        await using var provider = services.BuildServiceProvider();
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(), protector, new CountingGuard(), tokenHttp,
            new McpOAuthService(tokenHttp, new CountingGuard(), logs.For<McpOAuthService>()), logs.For<McpTokenService>());
        var factory = new McpConnectionFactory(protector, new CountingGuard(), tokens, world.Db, logs.For<McpConnectionFactory>());
        var service = new McpServerService(world.Db, new McpClient(factory, mcpHttp, NullLoggerFactory.Instance, TimeSpan.FromSeconds(5)),
            logs.For<McpServerService>());
        var mcp = new McpCallSnippetHandler(world.Db, service, World.RealGate(world.Db, world.Me, new World.TwoOperationIndex()));
        var ok = new Canned("canned_ok", new SnippetResult { Success = true, Change = StepChange.Unchanged, Output = JsonSerializer.SerializeToElement(new { echoed = RefreshSecret }) });
        var failed = new Canned("canned_failed", SnippetResult.Fail($"upstream said {RefreshSecret}", "tool_error"));
        var snippets = new[] { mcp.Type, ok.Type, failed.Type }.ToDictionary(t => t,
            t => new Snippet { SnippetId = Guid.NewGuid(), Name = t, Type = t, Idempotency = "idempotent", ChangesState = false });
        await using (var db = world.Other())
        {
            db.Snippets.AddRange(snippets.Values);
            await db.SaveChangesAsync();
        }
        await using var scope = new ServiceCollection().BuildServiceProvider();
        var nodes = new nashira_backend.Services.Workflow.SnippetNodeExecutor(world.Db, new Handlers(mcp, ok, failed), scope,
            new nashira_backend.Services.Engine.VariableResolver(NullLogger<nashira_backend.Services.Engine.VariableResolver>.Instance),
            new nashira_backend.Services.Workflow.WorkflowExecutionScope(), NullLogger<nashira_backend.Services.Workflow.SnippetNodeExecutor>.Instance);
        var steps = JsonSerializer.SerializeToElement(new object[]
        {
            new { id = "mcp", snippet_id = snippets[mcp.Type].SnippetId, config_overrides = new { server = "srv", tool = "list_vms", arguments = new { }, redact_output = true } },
            new { id = "ok", snippet_id = snippets[ok.Type].SnippetId, config_overrides = new { redact_output = true } },
            new { id = "failed", snippet_id = snippets[failed.Type].SnippetId, config_overrides = new { redact_output = true } },
        });
        using var edges = JsonDocument.Parse("[]");

        var run = await new nashira_backend.Services.Workflow.WorkflowExecutor().RunAsync(nashira_backend.Services.Workflow.Dag.Parse(steps, edges.RootElement), nodes,
            new nashira_backend.Services.Workflow.WorkflowExecutionContext(Guid.NewGuid(), "test", "operator", DateTime.UtcNow), stopOnFailure: false,
            CancellationToken.None);

        var byId = run.Steps.ToDictionary(s => s.NodeId);
        Assert.Equal(McpAuthUnavailableException.FailureCode, byId["mcp"].ErrorCode);
        Assert.False(byId["mcp"].Retryable);
        Assert.Equal(StepOutputPrivacy.Redacted, byId["mcp"].Error);
        Assert.Equal(1, tokenHttp.Requests);
        Assert.Equal(0, mcpHttp.Requests);
        Assert.Null(byId["ok"].ErrorCode);
        Assert.Contains(StepOutputPrivacy.Redacted, byId["ok"].Output);
        Assert.Equal("output_redacted", byId["failed"].ErrorCode);
        var seen = string.Join("\n", run.Steps.Select(s => $"{s.Output}|{s.Error}|{s.Logs}")) + "\n" + string.Join("\n", logs.Lines);
        Assert.DoesNotContain(RefreshSecret, seen);
        Assert.DoesNotContain("expired-access", seen);
    }

    private sealed class NoTokens : IMcpTokenService
    {
        public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
