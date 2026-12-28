using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using Kit = nashira_backend.Tests.Security.DefenseInDepth.McpOAuthBindingKit;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// MCP OAuth with concurrent writers: every writer of the encrypted auth config swaps it conditionally (a token
// refresh can neither restore a consumed pending authorization nor overwrite fresh tokens, and does not
// break a callback either), the initiator's authority and the server's configuration are checked again in the
// final write, a failed callback cannot downgrade a newer authorization, an older successful exchange cannot
// replace a newer completed authorization, a health check cannot write consumed state back, and a pending
// authorization is bound to the configuration it was started for.
public sealed class McpOAuthConcurrentWritersTests
{
    private readonly string _dbName = $"mcp-oauth-writers-{Guid.NewGuid()}";
    private readonly IDataProtectionProvider _dp = new EphemeralDataProtectionProvider();
    private readonly Kit.GatedOAuth _oauth = new();

    private AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task<(Guid ServerId, Guid AdminId, string State)> StartedAsync(McpAuthConfig? initial = null, ISecretProtector? protector = null)
    {
        await using var db = Db();
        var server = Kit.Server();
        if (initial is not null) server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(initial, protector ?? Kit.Protector);
        var admin = Kit.Admin();
        db.McpServers.Add(server);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        var flow = protector is null ? Kit.Flow(db, _oauth, _dp)
            : new McpOAuthFlowService(db, _oauth, protector, _dp, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance);
        var start = await flow.StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
        Assert.Null(start.Error);
        return (server.McpServerId, admin.UserId, Kit.State(start.AuthorizationUrl!));
    }

    private async Task<string> CallbackAsync(Guid id, string state, string? code = "code")
    {
        await using var db = Db();
        return await Kit.Flow(db, _oauth, _dp).HandleCallbackAsync(id, code, state, null, Kit.Callback);
    }

    private McpAuthConfig Stored(Guid id)
    {
        using var db = Db();
        return Kit.Stored(db, id);
    }

    private string Status(Guid id)
    {
        using var db = Db();
        return db.McpServers.AsNoTracking().Single(s => s.McpServerId == id).Status;
    }

    private McpTokenService TokenService()
    {
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName))
            .BuildServiceProvider();
        return new McpTokenService(services.GetRequiredService<IServiceScopeFactory>(), Kit.Protector, new AllowAllGuard(),
            new NoHttp(), _oauth, NullLogger<McpTokenService>.Instance);
    }

    private static McpAuthConfig WithExpiredTokens() => new()
    {
        ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
        AccessToken = "OLD", RefreshToken = "RT-OLD", ExpiresAt = DateTime.UtcNow.AddMinutes(-5),
    };

    // ── token renewal against a callback ────────────────────────────────────

    [Fact]
    public async Task A_token_refresh_overtaken_by_a_callback_neither_restores_the_pending_state_nor_overwrites_the_new_tokens()
    {
        var (id, _, state) = await StartedAsync(WithExpiredTokens());
        _oauth.RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        var renewal = TokenService().GetValidAccessTokenAsync(loaded, default);
        await _oauth.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, state));
        _oauth.RefreshGate.SetResult();
        var renewed = await renewal;

        Assert.Equal("REFRESHED", renewed);   // the token service's own call still uses what it obtained
        var stored = Stored(id);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.Equal("REFRESH", stored.RefreshToken);
        Assert.Null(stored.CodeVerifier);
        Assert.Null(stored.StateNonce);
        Assert.Null(stored.PendingInitiatedBy);
    }

    [Fact]
    public async Task A_token_refresh_that_lands_first_keeps_the_pending_authorization_and_the_callback_still_completes()
    {
        var (id, _, state) = await StartedAsync(WithExpiredTokens());
        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);

        Assert.Equal("REFRESHED", await TokenService().GetValidAccessTokenAsync(loaded, default));
        var afterRefresh = Stored(id);
        Assert.Equal("REFRESHED", afterRefresh.AccessToken);
        Assert.NotNull(afterRefresh.CodeVerifier);   // the pending authorization was kept as it was

        Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, state));
        Assert.Equal("ACCESS", Stored(id).AccessToken);
    }

    [Fact]
    public async Task A_token_refresh_during_the_exchange_does_not_lose_the_callbacks_tokens()
    {
        var (id, _, state) = await StartedAsync(WithExpiredTokens());
        _oauth.OnExchange = async n =>
        {
            if (n != 1) return;
            McpServer loaded;
            await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
            await TokenService().GetValidAccessTokenAsync(loaded, default);
        };

        Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, state));
        Assert.Equal("ACCESS", Stored(id).AccessToken);
        Assert.Equal(Integration.StatusHealthy, Status(id));
    }

    // ── a callback in flight does not cost a refresh its rotated token ───────

    [Theory]
    [InlineData("denied")]
    [InlineData("exchange_failed")]
    public async Task A_refresh_overlapping_a_callback_that_then_fails_keeps_its_rotated_refresh_token(string outcome)
    {
        // The refresh starts from the config with the pending authorization; the callback claims it while the
        // refresh is at the token endpoint, and is then denied (or its exchange fails). The provider has
        // rotated the refresh token: the successor must be stored, or the server is left with the invalidated
        // predecessor.
        var (id, _, state) = await StartedAsync(WithExpiredTokens());
        _oauth.RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.FailExchange = _ => new McpOAuthFailedException("invalid_grant");

        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        var renewal = TokenService().GetValidAccessTokenAsync(loaded, default);
        await _oauth.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string redirect;
        await using (var db = Db())
            redirect = outcome == "denied"
                ? await Kit.Flow(db, _oauth, _dp).HandleCallbackAsync(id, null, state, "access_denied", Kit.Callback)
                : await Kit.Flow(db, _oauth, _dp).HandleCallbackAsync(id, "code", state, null, Kit.Callback);
        Assert.EndsWith(outcome == "denied" ? "mcp_error=access_denied" : "mcp_error=exchange_failed", redirect);

        _oauth.RefreshGate.SetResult();
        Assert.Equal("REFRESHED", await renewal);
        var stored = Stored(id);
        Assert.Equal("RT-REFRESHED", stored.RefreshToken);
        Assert.Equal("REFRESHED", stored.AccessToken);
        Assert.False(stored.HasPendingAuthorization);
    }

    [Fact]
    public async Task An_older_exchange_finishing_while_a_newer_claim_is_still_exchanging_stores_nothing()
    {
        var (id, admin, firstState) = await StartedAsync();
        var secondExchangeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>? second = null;
        _oauth.TokensFor = n => n == 1
            ? new McpOAuthTokens("ACCESS-OLDER", "REFRESH-OLDER", DateTime.UtcNow.AddHours(1))
            : new McpOAuthTokens("ACCESS-NEWER", "REFRESH-NEWER", DateTime.UtcNow.AddHours(1));
        _oauth.OnExchange = async n =>
        {
            if (n == 2)
            {
                secondExchangeStarted.SetResult();
                await releaseSecond.Task;
                return;
            }
            // While the first exchange runs, the admin starts again and that newer callback claims it; its own
            // exchange is still running when the first one finishes.
            string newerState;
            await using (var db = Db())
                newerState = Kit.State((await Kit.Flow(db, _oauth, _dp).StartAsync(id, admin, Kit.Callback)).AuthorizationUrl!);
            second = Task.Run(() => CallbackAsync(id, newerState, "second-code"));
            await secondExchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, firstState));
        releaseSecond.SetResult();
        Assert.Contains($"mcp_authorized={id}", await second!);

        var stored = Stored(id);
        Assert.Equal("ACCESS-NEWER", stored.AccessToken);
        Assert.Equal("REFRESH-NEWER", stored.RefreshToken);
        Assert.Null(stored.AuthorizationClaim);
    }

    // ── renewal and start are bound to the server configuration ─────────────

    private async Task<Guid> SeededAsync(McpAuthConfig config, string authType = McpServer.AuthOAuthAuthorizationCode)
    {
        await using var db = Db();
        var server = Kit.Server();
        server.AuthType = authType;
        server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(config, Kit.Protector);
        db.McpServers.Add(server);
        db.Users.Add(Kit.Admin());
        await db.SaveChangesAsync();
        return server.McpServerId;
    }

    [Theory]
    [InlineData("url")]
    [InlineData("auth_type")]
    [InlineData("private_network")]
    public async Task A_refresh_overtaken_by_a_reconfiguration_stores_nothing_on_the_new_configuration(string change)
    {
        // No pending authorization, so the admin edit leaves the encrypted config byte for byte as it was: only
        // the binding to the server settings the refresh ran against can notice it.
        var id = await SeededAsync(WithExpiredTokens());
        _oauth.RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        var renewal = TokenService().GetValidAccessTokenAsync(loaded, default);
        await _oauth.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        byte[]? before;
        await using (var db = Db())
        {
            before = (await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id)).AuthConfigEncrypted;
            if (change == "auth_type")
            {
                var row = await db.McpServers.SingleAsync(s => s.McpServerId == id);
                row.AuthType = McpServer.AuthOAuthClientCredentials;
                await db.SaveChangesAsync();
            }
            else
            {
                var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                    NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
                await controller.Update(id, change == "url"
                    ? new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" }
                    : new UpdateMcpServer { AllowPrivateNetwork = true }, default);
            }
        }
        Assert.Equal(before, CurrentCipher(id));

        _oauth.RefreshGate.SetResult();
        Assert.Equal("REFRESHED", await renewal);   // the call it was made for still uses it
        var stored = Stored(id);
        Assert.Equal("OLD", stored.AccessToken);
        Assert.Equal("RT-OLD", stored.RefreshToken);
    }

    private byte[]? CurrentCipher(Guid id)
    {
        using var db = Db();
        return db.McpServers.AsNoTracking().Single(s => s.McpServerId == id).AuthConfigEncrypted;
    }

    [Fact]
    public async Task An_authorize_start_overtaken_by_a_url_change_stores_nothing()
    {
        var id = await SeededAsync(new McpAuthConfig { ClientId = "cid", TokenUrl = "https://as.example.test/token" });
        Guid adminId;
        await using (var db = Db()) adminId = (await db.Users.AsNoTracking().FirstAsync()).UserId;
        _oauth.OnResolveMetadata = async () =>
        {
            _oauth.OnResolveMetadata = null;
            await using var db = Db();
            var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
            await controller.Update(id, new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" }, default);
        };

        McpOAuthStartResult start;
        await using (var db = Db()) start = await Kit.Flow(db, _oauth, _dp).StartAsync(id, adminId, Kit.Callback);

        Assert.Null(start.AuthorizationUrl);
        Assert.NotNull(start.Error);
        // Nothing discovered against the old endpoint is stored: no pending authorization, no endpoints added.
        var stored = Stored(id);
        Assert.False(stored.HasPendingAuthorization);
        Assert.Null(stored.AuthorizationEndpoint);
    }

    [Fact]
    public async Task A_client_credentials_grant_is_not_merged_into_a_config_for_another_client()
    {
        var id = await SeededAsync(new McpAuthConfig
        {
            ClientId = "cid-old", ClientSecret = "secret-old", TokenUrl = "https://as.example.test/token",
        }, McpServer.AuthOAuthClientCredentials);
        var http = new TokenEndpoint(async () =>
        {
            // While the grant is on the wire an admin replaces the config with another client. The endpoint and
            // network settings stay, so only the grant identity tells the two configs apart.
            await using var db = Db();
            var row = await db.McpServers.SingleAsync(s => s.McpServerId == id);
            row.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid-new", ClientSecret = "secret-new", TokenUrl = "https://as.example.test/token",
            }, Kit.Protector);
            await db.SaveChangesAsync();
        });
        var services = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName)).BuildServiceProvider();
        var tokens = new McpTokenService(services.GetRequiredService<IServiceScopeFactory>(), Kit.Protector, new AllowAllGuard(),
            http, _oauth, NullLogger<McpTokenService>.Instance);

        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        Assert.Equal("CC-TOKEN", await tokens.GetValidAccessTokenAsync(loaded, default));

        var stored = Stored(id);
        Assert.Equal("cid-new", stored.ClientId);
        Assert.Null(stored.AccessToken);
        Assert.Null(stored.ExpiresAt);
    }

    private sealed class TokenEndpoint(Func<Task> whileInFlight) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(whileInFlight));

        private sealed class Handler(Func<Task> whileInFlight) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                await whileInFlight();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"CC-TOKEN\",\"expires_in\":3600}", System.Text.Encoding.UTF8, "application/json"),
                };
            }
        }
    }

    // ── authority lost during the exchange ──────────────────────────────────

    [Theory]
    [InlineData("demoted")]
    [InlineData("inactive")]
    [InlineData("removed")]
    public async Task An_initiator_who_loses_authority_during_the_exchange_installs_no_tokens(string change)
    {
        var (id, admin, state) = await StartedAsync();
        _oauth.DuringExchange = async () =>
        {
            await using var db = Db();
            var user = await db.Users.SingleAsync(u => u.UserId == admin);
            switch (change)
            {
                case "demoted": user.Role = "operator"; break;
                case "inactive": user.IsActive = false; break;
                case "removed": db.Users.Remove(user); break;
            }
            await db.SaveChangesAsync();
        };

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, state));
        Assert.Equal(1, _oauth.Exchanges);
        Assert.Null(Stored(id).AccessToken);
        Assert.NotEqual(Integration.StatusHealthy, Status(id));
    }

    // ── a failed callback cannot downgrade a newer authorization ────────────

    [Fact]
    public async Task A_failing_exchange_overtaken_by_a_newer_successful_authorization_leaves_it_healthy()
    {
        var (id, admin, firstState) = await StartedAsync();
        _oauth.FailExchange = n => n == 1 ? new McpOAuthFailedException("invalid_grant") : null;
        _oauth.OnExchange = async n =>
        {
            if (n != 1) return;
            // While the first exchange runs (and before it fails), the admin starts again and completes.
            await using var db = Db();
            var start = await Kit.Flow(db, _oauth, _dp).StartAsync(id, admin, Kit.Callback);
            Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, Kit.State(start.AuthorizationUrl!), "second-code"));
        };

        Assert.EndsWith("mcp_error=exchange_failed", await CallbackAsync(id, firstState));

        Assert.Equal(Integration.StatusHealthy, Status(id));
        Assert.Equal("ACCESS", Stored(id).AccessToken);
    }

    // ── an older successful exchange cannot replace a newer authorization ───

    [Fact]
    public async Task An_older_successful_exchange_finishing_after_a_newer_completed_authorization_stores_nothing()
    {
        var (id, admin, firstState) = await StartedAsync();
        _oauth.TokensFor = n => n == 1
            ? new McpOAuthTokens("ACCESS-OLDER", "REFRESH-OLDER", DateTime.UtcNow.AddHours(1))
            : new McpOAuthTokens("ACCESS-NEWER", "REFRESH-NEWER", DateTime.UtcNow.AddHours(1));
        _oauth.OnExchange = async n =>
        {
            if (n != 1) return;
            // While the first exchange runs, the admin starts again and that newer authorization completes.
            await using var db = Db();
            var start = await Kit.Flow(db, _oauth, _dp).StartAsync(id, admin, Kit.Callback);
            Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, Kit.State(start.AuthorizationUrl!), "second-code"));
        };

        // The first exchange then succeeds too, but its grant belongs to the older authorization.
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, firstState));

        Assert.Equal(2, _oauth.Exchanges);
        var stored = Stored(id);
        Assert.Equal("ACCESS-NEWER", stored.AccessToken);
        Assert.Equal("REFRESH-NEWER", stored.RefreshToken);
        Assert.NotNull(stored.AuthorizationGeneration);
        Assert.Equal(Integration.StatusHealthy, Status(id));
    }

    [Fact]
    public async Task A_token_refresh_keeps_the_authorization_generation_of_the_grant_it_renews()
    {
        var (id, _, state) = await StartedAsync();
        _oauth.TokensFor = _ => new McpOAuthTokens("ACCESS", "REFRESH", DateTime.UtcNow.AddMinutes(-1));
        Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, state));
        var generation = Stored(id).AuthorizationGeneration;
        Assert.NotNull(generation);

        McpServer loaded;
        await using (var db = Db()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        Assert.Equal("REFRESHED", await TokenService().GetValidAccessTokenAsync(loaded, default));
        Assert.Equal("REFRESHED", Stored(id).AccessToken);
        Assert.Equal(generation, Stored(id).AuthorizationGeneration);
    }

    // ── the server reconfigured during the exchange ─────────────────────────

    [Theory]
    [InlineData("url")]
    [InlineData("private_network")]
    [InlineData("tls_skip_verify")]
    public async Task A_change_through_the_controller_during_the_exchange_stores_no_tokens(string change)
    {
        var (id, _, state) = await StartedAsync();
        _oauth.DuringExchange = async () =>
        {
            // The claim already consumed the pending authorization, so the controller has nothing to clear; only
            // the final write's own check of the server's settings can stop the tokens now.
            await using var db = Db();
            var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
            await controller.Update(id, change switch
            {
                "url" => new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" },
                "private_network" => new UpdateMcpServer { AllowPrivateNetwork = true },
                _ => new UpdateMcpServer { TlsSkipVerify = true },
            }, default);
        };

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, state));

        Assert.Equal(1, _oauth.Exchanges);
        var stored = Stored(id);
        Assert.Null(stored.AccessToken);
        Assert.Null(stored.RefreshToken);
        Assert.NotEqual(Integration.StatusHealthy, Status(id));
    }

    // ── a health check cannot write consumed state back ─────────────────────

    [Fact]
    public async Task A_health_check_whose_request_is_in_flight_during_a_callback_does_not_write_the_older_config_back()
    {
        var (id, _, state) = await StartedAsync(WithExpiredTokens());
        var services = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName)).BuildServiceProvider();
        var tokens = new McpTokenService(services.GetRequiredService<IServiceScopeFactory>(), Kit.Protector, new AllowAllGuard(),
            new NoHttp(), _oauth, NullLogger<McpTokenService>.Instance);

        await using var db = Db();
        // The check builds its connection (the token service renews the expired grant, keeping the pending
        // authorization), and while its request is on the wire the callback consumes that authorization and
        // stores new tokens. Then the check saves its status through its own tracked copy of the server.
        var client = new DelayedTransportClient(
            new McpConnectionFactory(Kit.Protector, new AllowAllGuard(), tokens, db, NullLogger<McpConnectionFactory>.Instance),
            async () => Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, state)));
        var health = await new McpServerService(db, client, NullLogger<McpServerService>.Instance).CheckAsync(id, default);

        Assert.Equal(Integration.StatusHealthy, health.Status);
        Assert.Equal(1, client.Connections);
        var stored = Stored(id);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.Equal("REFRESH", stored.RefreshToken);
        Assert.False(stored.HasPendingAuthorization);
    }

    // A transport that is slow: the connection is built (token included), then `whileInFlight` runs before the
    // answer (no tools) comes back.
    internal sealed class DelayedTransportClient(McpConnectionFactory factory, Func<Task> whileInFlight) : IMcpClient
    {
        public int Connections { get; private set; }

        public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct)
        {
            await factory.CreateAsync(server, ct);
            Connections++;
            await whileInFlight();
            return [];
        }

        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // ── a pending authorization belongs to its configuration ────────────────

    [Theory]
    [InlineData("url")]
    [InlineData("auth_type")]
    [InlineData("private_network")]
    public async Task A_callback_after_a_security_sensitive_change_is_refused_and_consumed(string change)
    {
        var (id, _, state) = await StartedAsync();
        await using (var db = Db())
        {
            // Written straight to the row, past the controller (which would also clear the pending fields).
            var server = await db.McpServers.SingleAsync(s => s.McpServerId == id);
            switch (change)
            {
                case "url": server.Url = "https://elsewhere.example.test/mcp"; break;
                case "auth_type": server.AuthType = McpServer.AuthBearer; break;
                case "private_network": server.AllowPrivateNetwork = true; break;
            }
            await db.SaveChangesAsync();
        }

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, state));
        Assert.Equal(0, _oauth.Exchanges);
        Assert.Null(Stored(id).CodeVerifier);
    }

    [Fact]
    public async Task The_controller_clears_a_pending_authorization_on_a_sensitive_change_and_never_accepts_one_from_the_client()
    {
        var (id, _, state) = await StartedAsync();
        await using (var db = Db())
        {
            var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
            await controller.Update(id, new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" }, default);
        }
        Assert.Null(Stored(id).CodeVerifier);
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, state));

        // A client-supplied auth_config cannot plant a verifier, nonce, initiator or binding.
        await using (var db = Db())
        {
            var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
            var planted = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["client_id"] = "cid", ["code_verifier"] = "planted", ["state_nonce"] = "planted",
                ["pending_initiated_by"] = Guid.NewGuid(), ["pending_binding"] = "planted",
                ["authorization_generation"] = "planted",
            });
            await controller.Update(id, new UpdateMcpServer { AuthConfig = planted }, default);
        }
        var stored = Stored(id);
        Assert.Equal("cid", stored.ClientId);
        Assert.False(stored.HasPendingAuthorization);
        Assert.Null(stored.AuthorizationGeneration);
    }

    [Fact]
    public async Task An_admin_update_racing_a_token_refresh_is_refused_rather_than_undoing_it()
    {
        var (id, _, _) = await StartedAsync(WithExpiredTokens());
        await using var db = Db();
        var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
            NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
        // The controller's row is loaded first; then a refresh rewrites the config; then the update saves.
        var loaded = await db.McpServers.SingleAsync(s => s.McpServerId == id);
        McpServer copy;
        await using (var other = Db()) copy = await other.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == id);
        await TokenService().GetValidAccessTokenAsync(copy, default);

        await Assert.ThrowsAsync<nashira_backend.Exceptions.ConflictException>(() =>
            controller.Update(id, new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" }, default));
        Assert.Equal("REFRESHED", Stored(id).AccessToken);
        Assert.NotNull(loaded);
    }

    // ── the real protector, separate contexts ───────────────────────────────

    [Fact]
    public async Task The_flow_round_trips_with_the_real_secret_protector_across_separate_contexts()
    {
        var protector = new SecretProtector(_dp, NullLogger<SecretProtector>.Instance);
        var (id, _, state) = await StartedAsync(new McpAuthConfig { ClientId = "cid", TokenUrl = "https://as.example.test/token" }, protector);

        string redirect;
        await using (var db = Db())
            redirect = await new McpOAuthFlowService(db, _oauth, protector, _dp,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance)
                .HandleCallbackAsync(id, "code", state, null, Kit.Callback);

        Assert.Contains($"mcp_authorized={id}", redirect);
        await using var check = Db();
        var stored = McpAuthConfigCodec.Decrypt(check.McpServers.AsNoTracking().Single(s => s.McpServerId == id).AuthConfigEncrypted, protector);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.False(stored.HasPendingAuthorization);
    }

    private sealed class AllowAllGuard : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no HTTP in this test");
    }
}
