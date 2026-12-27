using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using nashira_backend.Controllers;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Mcp;
using nashira_backend.Tests.Security.Integrations;
using Kit = nashira_backend.Tests.Security.DefenseInDepth.McpOAuthBindingKit;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// On a real Postgres (skipped unless NASHIRA_TEST_PG is set): the MCP OAuth pending authorization is
// claimed by one conditional UPDATE, so of several callbacks racing on separate connections exactly one
// exchanges the code; the final write re-checks the server's settings, so an admin edit made through the
// controller during the exchange stores no tokens; a health check cannot write a consumed authorization back;
// an admin update is one transaction; and the Phase28 migration adds git_repositories.AllowPrivateNetwork
// (false for existing rows) and goes down and up again.
public sealed class McpOAuthCallbackBindingPostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private const string Phase27 = "20261226120000_Phase27_BuiltinSkillOverrides";
    private const string Phase28 = "20261226150000_Phase28_GitRepositoryPrivateNetwork";

    [PostgresFact]
    public async Task Racing_callbacks_on_separate_connections_exchange_the_code_exactly_once()
    {
        var dp = new EphemeralDataProtectionProvider();
        var oauth = new Kit.GatedOAuth();
        Guid serverId;
        string state;
        await using (var db = pg.NewContext())
        {
            var server = Kit.Server();
            var admin = Kit.Admin();
            db.McpServers.Add(server);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            var start = await Kit.Flow(db, oauth, dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
            Assert.Null(start.Error);
            serverId = server.McpServerId;
            state = Kit.State(start.AuthorizationUrl!);
        }

        oauth.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var barrier = new Barrier(8);
        var barrierTimeouts = 0;
        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var db = pg.NewContext();
            var flow = Kit.Flow(db, oauth, dp);
            // Every caller has read and matched the pending authorization before any of them claims it: the
            // barrier sits at the real claim boundary, inside the service.
            // A barrier that times out means the callers were not lined up: the test fails instead of passing on a
            // weaker interleaving.
            flow.BeforeClaim = () => Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(20)))
                {
                    Interlocked.Increment(ref barrierTimeouts);
                    throw new TimeoutException("the concurrent callbacks never all reached the claim");
                }
            });
            return await flow.HandleCallbackAsync(serverId, "code", state, null, Kit.Callback);
        })).ToList();

        await oauth.FirstExchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (calls.Count(c => c.IsCompleted) < calls.Count - 1 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        // While the winner's exchange is held open, no connection to this database sits in a transaction.
        Assert.Equal(0L, await IdleInTransactionAsync());
        oauth.Gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(0, Volatile.Read(ref barrierTimeouts));
        Assert.Equal(1, oauth.Exchanges);
        Assert.Single(results, r => r.Contains($"mcp_authorized={serverId}"));
        Assert.Equal(calls.Count - 1, results.Count(r => r.EndsWith("mcp_error=invalid_callback")));
        await using var check = pg.NewContext();
        var stored = Kit.Stored(check, serverId);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.Null(stored.CodeVerifier);
        Assert.Null(stored.PendingInitiatedBy);
        Assert.Equal(Integration.StatusHealthy, (await check.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == serverId)).Status);
    }

    [PostgresFact]
    public async Task A_failed_exchange_on_postgres_leaves_nothing_to_replay()
    {
        var dp = new EphemeralDataProtectionProvider();
        var oauth = new Kit.GatedOAuth { ThrowOnExchange = new InvalidOperationException("boom") };
        await using var db = pg.NewContext();
        var server = Kit.Server();
        var admin = Kit.Admin();
        db.McpServers.Add(server);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        var start = await Kit.Flow(db, oauth, dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
        var state = Kit.State(start.AuthorizationUrl!);

        Assert.EndsWith("mcp_error=exchange_failed",
            await Kit.Flow(db, oauth, dp).HandleCallbackAsync(server.McpServerId, "code", state, null, Kit.Callback));
        oauth.ThrowOnExchange = null;
        await using var second = pg.NewContext();
        Assert.EndsWith("mcp_error=invalid_callback",
            await Kit.Flow(second, oauth, dp).HandleCallbackAsync(server.McpServerId, "code", state, null, Kit.Callback));
        Assert.Equal(1, oauth.Exchanges);
        Assert.Equal(McpServer.StatusNeedsAuthorization,
            (await second.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == server.McpServerId)).Status);
    }

    [PostgresFact]
    public async Task Phase28_adds_allow_private_network_false_for_existing_rows_and_goes_down_and_up()
    {
        await using var db = pg.NewContext();
        Assert.Contains(Phase28, await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Phase27);
        Assert.False(await ColumnExistsAsync());

        // A row written before the column existed.
        await using (var conn = new NpgsqlConnection(pg.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO git_repositories ("GitRepositoryId", "Name", "Url", "DefaultBranch", "IsActive", "CreatedAt", "UpdatedAt")
                VALUES (@id, 'legacy', 'https://git.example.test/r.git', 'main', true, now(), now())
                """, conn);
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        }

        await migrator.MigrateAsync();
        Assert.True(await ColumnExistsAsync());
        await using var check = pg.NewContext();
        var legacy = await check.GitRepositories.AsNoTracking().SingleAsync(r => r.Name == "legacy");
        Assert.False(legacy.AllowPrivateNetwork);
    }

    [PostgresFact]
    public async Task A_token_refresh_overtaken_by_a_callback_on_postgres_restores_nothing_and_overwrites_nothing()
    {
        var dp = new EphemeralDataProtectionProvider();
        var oauth = new Kit.GatedOAuth { RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        Guid serverId;
        string state;
        await using (var db = pg.NewContext())
        {
            var server = Kit.Server();
            server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
                AccessToken = "OLD", RefreshToken = "RT-OLD", ExpiresAt = DateTime.UtcNow.AddMinutes(-5),
            }, Kit.Protector);
            var admin = Kit.Admin();
            db.McpServers.Add(server);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            var start = await Kit.Flow(db, oauth, dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
            serverId = server.McpServerId;
            state = Kit.State(start.AuthorizationUrl!);
        }

        var provider = new ServiceCollection()
            .AddDbContext<nashira_backend.Data.Db.AppDbContext>(o => o.UseNpgsql(pg.ConnectionString))
            .BuildServiceProvider();
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(),
            Kit.Protector, new AllowAll(), new NoHttp(), oauth, Microsoft.Extensions.Logging.Abstractions.NullLogger<McpTokenService>.Instance);
        McpServer loaded;
        await using (var db = pg.NewContext()) loaded = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == serverId);
        var renewal = tokens.GetValidAccessTokenAsync(loaded, default);
        await oauth.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await using (var db = pg.NewContext())
            Assert.Contains($"mcp_authorized={serverId}", await Kit.Flow(db, oauth, dp).HandleCallbackAsync(serverId, "code", state, null, Kit.Callback));
        oauth.RefreshGate!.SetResult();
        Assert.Equal("REFRESHED", await renewal);

        await using var check = pg.NewContext();
        var stored = Kit.Stored(check, serverId);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.False(stored.HasPendingAuthorization);
    }

    [PostgresFact]
    public async Task A_url_change_through_the_controller_while_the_exchange_is_paused_stores_no_tokens()
    {
        var dp = new EphemeralDataProtectionProvider();
        var oauth = new Kit.GatedOAuth();
        Guid serverId;
        string state;
        await using (var db = pg.NewContext())
        {
            var server = Kit.Server();
            var admin = Kit.Admin();
            db.McpServers.Add(server);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            var start = await Kit.Flow(db, oauth, dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
            serverId = server.McpServerId;
            state = Kit.State(start.AuthorizationUrl!);
        }

        // The exchange is held while an admin moves the server to another URL, on another connection.
        oauth.DuringExchange = async () =>
        {
            await using var db = pg.NewContext();
            var controller = new McpServerController(db, new HardeningTestUser(), Kit.Protector,
                NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
            await controller.Update(serverId, new UpdateMcpServer { Url = "https://elsewhere.example.test/mcp" }, default);
        };

        await using (var db = pg.NewContext())
            Assert.EndsWith("mcp_error=invalid_callback",
                await Kit.Flow(db, oauth, dp).HandleCallbackAsync(serverId, "code", state, null, Kit.Callback));

        Assert.Equal(1, oauth.Exchanges);
        await using var check = pg.NewContext();
        var stored = Kit.Stored(check, serverId);
        Assert.Null(stored.AccessToken);
        Assert.Null(stored.RefreshToken);
        var row = await check.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == serverId);
        Assert.Equal("https://elsewhere.example.test/mcp", row.Url);
        Assert.NotEqual(Integration.StatusHealthy, row.Status);
    }

    [PostgresFact]
    public async Task A_health_check_in_flight_during_a_callback_on_postgres_does_not_write_the_older_config_back()
    {
        var dp = new EphemeralDataProtectionProvider();
        var oauth = new Kit.GatedOAuth();
        Guid serverId;
        string state;
        await using (var db = pg.NewContext())
        {
            var server = Kit.Server();
            server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
                AccessToken = "OLD", RefreshToken = "RT-OLD", ExpiresAt = DateTime.UtcNow.AddMinutes(-5),
            }, Kit.Protector);
            var admin = Kit.Admin();
            db.McpServers.Add(server);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            var start = await Kit.Flow(db, oauth, dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
            serverId = server.McpServerId;
            state = Kit.State(start.AuthorizationUrl!);
        }

        var provider = new ServiceCollection()
            .AddDbContext<nashira_backend.Data.Db.AppDbContext>(o => o.UseNpgsql(pg.ConnectionString))
            .BuildServiceProvider();
        var tokens = new McpTokenService(provider.GetRequiredService<IServiceScopeFactory>(),
            Kit.Protector, new AllowAll(), new NoHttp(), oauth, Microsoft.Extensions.Logging.Abstractions.NullLogger<McpTokenService>.Instance);

        // The health check loads the server tracked, renews the grant while building its connection, and saves
        // its status after the request returns; the callback completes while that request is in flight.
        await using var checkDb = pg.NewContext();
        var client = new McpOAuthConcurrentWritersTests.DelayedTransportClient(
            new McpConnectionFactory(Kit.Protector, new AllowAll(), tokens, checkDb,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<McpConnectionFactory>.Instance),
            async () =>
            {
                await using var db = pg.NewContext();
                Assert.Contains($"mcp_authorized={serverId}", await Kit.Flow(db, oauth, dp).HandleCallbackAsync(serverId, "code", state, null, Kit.Callback));
            });
        var health = await new McpServerService(checkDb, client,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<McpServerService>.Instance).CheckAsync(serverId, default);

        Assert.Equal(Integration.StatusHealthy, health.Status);
        await using var check = pg.NewContext();
        var stored = Kit.Stored(check, serverId);
        Assert.Equal("ACCESS", stored.AccessToken);
        Assert.Equal("REFRESH", stored.RefreshToken);
        Assert.False(stored.HasPendingAuthorization);
    }

    [PostgresFact]
    public async Task An_admin_update_whose_save_fails_after_the_auth_swap_rolls_the_new_credentials_back()
    {
        Guid serverId;
        string name;
        byte[]? originalConfig;
        await using (var db = pg.NewContext())
        {
            var server = Kit.Server();
            db.McpServers.Add(server);
            await db.SaveChangesAsync();
            (serverId, name, originalConfig) = (server.McpServerId, server.Name, server.AuthConfigEncrypted);
        }

        // The name is free when the update checks it and taken (on another connection) by the time the update
        // saves: the save fails with 409 after the conditional swap of the auth config has already run.
        var taken = "taken-" + Guid.NewGuid().ToString("N")[..8];
        await using var updateDb = pg.NewContext(new BeforeFirstSave(async () =>
        {
            await using var other = pg.NewContext();
            var rival = Kit.Server();
            rival.Name = taken;
            other.McpServers.Add(rival);
            await other.SaveChangesAsync();
        }));
        var controller = new McpServerController(updateDb, new HardeningTestUser(), Kit.Protector,
            NullProxy.For<IMcpServerService>(), NullProxy.For<IAuditLogger>());
        var newCredentials = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["client_id"] = "new-client", ["client_secret"] = "new-secret",
        });

        var conflict = await Assert.ThrowsAsync<ConflictException>(() => controller.Update(serverId, new UpdateMcpServer
        {
            Name = taken, Url = "https://elsewhere.example.test/mcp", AuthConfig = newCredentials,
        }, default));

        Assert.Equal("mcp_server_name_taken", conflict.Code);
        await using var check = pg.NewContext();
        var row = await check.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == serverId);
        Assert.Equal(name, row.Name);
        Assert.Equal("https://mcp.example.test/mcp", row.Url);
        Assert.Equal(originalConfig, row.AuthConfigEncrypted);
        var stored = Kit.Stored(check, serverId);
        Assert.Equal("cid", stored.ClientId);
        Assert.Null(stored.ClientSecret);
    }

    // Runs `before` once, when the context's first SaveChanges starts.
    private sealed class BeforeFirstSave(Func<Task> before) : SaveChangesInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await before();
            }
            return result;
        }
    }

    private async Task<long> IdleInTransactionAsync()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed class AllowAll : nashira_backend.Services.Net.IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no HTTP in this test");
    }

    private async Task<bool> ColumnExistsAsync()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'git_repositories' AND column_name = 'AllowPrivateNetwork'", conn);
        return (long)(await cmd.ExecuteScalarAsync())! == 1;
    }
}
