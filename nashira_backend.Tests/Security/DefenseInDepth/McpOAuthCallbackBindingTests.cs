using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using Kit = nashira_backend.Tests.Security.DefenseInDepth.McpOAuthBindingKit;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// The MCP OAuth callback binding (in-memory provider; the Postgres tests run the claim on a real database):
// the route id must match the state, the pending authorization is claimed once before the exchange and is
// consumed by every outcome, it completes only for an initiator who is still an active admin, a pending
// authorization from before the upgrade is refused, and a stale state never downgrades a healthy server.
public sealed class McpOAuthCallbackBindingTests
{
    private readonly string _dbName = $"mcp-oauth-binding-{Guid.NewGuid()}";
    private readonly IDataProtectionProvider _dp = new EphemeralDataProtectionProvider();
    private readonly Kit.GatedOAuth _oauth = new();

    private AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task<(Guid ServerId, Guid AdminId, string State)> StartedAsync(string role = "admin")
    {
        await using var db = Db();
        var server = Kit.Server();
        var admin = Kit.Admin(role: role);
        db.McpServers.Add(server);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        var start = await Kit.Flow(db, _oauth, _dp).StartAsync(server.McpServerId, admin.UserId, Kit.Callback);
        Assert.Null(start.Error);
        return (server.McpServerId, admin.UserId, Kit.State(start.AuthorizationUrl!));
    }

    private async Task<string> CallbackAsync(Guid routeId, string? code, string state, string? error = null)
    {
        await using var db = Db();
        return await Kit.Flow(db, _oauth, _dp).HandleCallbackAsync(routeId, code, state, error, Kit.Callback);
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

    [Fact]
    public async Task Start_records_the_initiating_admin_inside_the_encrypted_config()
    {
        var (id, admin, _) = await StartedAsync();
        var stored = Stored(id);
        Assert.Equal(admin, stored.PendingInitiatedBy);
        Assert.NotNull(stored.CodeVerifier);
        Assert.NotNull(stored.StateNonce);
    }

    [Fact]
    public async Task Start_without_an_initiator_is_refused()
    {
        await using var db = Db();
        var server = Kit.Server();
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var res = await Kit.Flow(db, _oauth, _dp).StartAsync(server.McpServerId, Guid.Empty, Kit.Callback);
        Assert.NotNull(res.Error);
        Assert.Null(Stored(server.McpServerId).CodeVerifier);
    }

    [Fact]
    public async Task A_callback_on_another_servers_route_is_refused_and_leaves_the_pending_authorization()
    {
        var (id, _, state) = await StartedAsync();

        var redirect = await CallbackAsync(Guid.NewGuid(), "code", state);

        Assert.EndsWith("mcp_error=invalid_callback", redirect);
        Assert.Equal(0, _oauth.Exchanges);
        Assert.NotNull(Stored(id).CodeVerifier);   // not consumed by someone else's route

        // The right route still completes it.
        Assert.Contains($"mcp_authorized={id}", await CallbackAsync(id, "code", state));
    }

    [Fact]
    public async Task Concurrent_callbacks_exchange_the_code_exactly_once()
    {
        var (id, _, state) = await StartedAsync();
        _oauth.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = CallbackAsync(id, "code", state);
        await _oauth.FirstExchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var others = Enumerable.Range(0, 4).Select(_ => CallbackAsync(id, "code", state)).ToList();
        var refused = await Task.WhenAll(others);
        _oauth.Gate.SetResult();
        var winner = await first;

        Assert.Equal(1, _oauth.Exchanges);
        Assert.Contains($"mcp_authorized={id}", winner);
        Assert.All(refused, r => Assert.EndsWith("mcp_error=invalid_callback", r));
        Assert.Equal("ACCESS", Stored(id).AccessToken);
        Assert.Equal(Integration.StatusHealthy, Status(id));
    }

    [Fact]
    public async Task Simultaneous_callbacks_exchange_the_code_exactly_once()
    {
        var (id, _, state) = await StartedAsync();
        _oauth.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var calls = Enumerable.Range(0, 6).Select(_ => Task.Run(() => CallbackAsync(id, "code", state))).ToList();
        await _oauth.FirstExchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (calls.Count(c => c.IsCompleted) < calls.Count - 1 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        _oauth.Gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, _oauth.Exchanges);
        Assert.Single(results, r => r.Contains($"mcp_authorized={id}"));
        Assert.Equal(calls.Count - 1, results.Count(r => r.EndsWith("mcp_error=invalid_callback")));
    }

    [Fact]
    public async Task An_error_callback_consumes_the_pending_authorization()
    {
        var (id, _, state) = await StartedAsync();

        Assert.EndsWith("mcp_error=access_denied", await CallbackAsync(id, null, state, "access_denied"));
        var stored = Stored(id);
        Assert.Null(stored.CodeVerifier);
        Assert.Null(stored.StateNonce);
        Assert.Null(stored.PendingInitiatedBy);

        // The same state with a code is now a replay.
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", state));
        Assert.Equal(0, _oauth.Exchanges);
    }

    [Fact]
    public async Task A_callback_without_a_code_consumes_the_pending_authorization()
    {
        var (id, _, state) = await StartedAsync();
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, null, state));
        Assert.Null(Stored(id).CodeVerifier);
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", state));
        Assert.Equal(0, _oauth.Exchanges);
    }

    [Fact]
    public async Task A_failed_exchange_consumes_the_pending_authorization()
    {
        var (id, _, state) = await StartedAsync();
        _oauth.ThrowOnExchange = new McpOAuthFailedException("invalid_grant");

        Assert.EndsWith("mcp_error=exchange_failed", await CallbackAsync(id, "bad-code", state));
        Assert.Null(Stored(id).CodeVerifier);
        Assert.Equal(McpServer.StatusNeedsAuthorization, Status(id));

        _oauth.ThrowOnExchange = null;
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "good-code", state));
        Assert.Equal(1, _oauth.Exchanges);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("inactive")]
    [InlineData("demoted")]
    public async Task An_initiator_who_is_no_longer_an_active_admin_cannot_complete_it(string change)
    {
        var (id, admin, state) = await StartedAsync();
        await using (var db = Db())
        {
            var user = await db.Users.SingleAsync(u => u.UserId == admin);
            switch (change)
            {
                case "removed": db.Users.Remove(user); break;
                case "inactive": user.IsActive = false; break;
                case "demoted": user.Role = "operator"; break;
            }
            await db.SaveChangesAsync();
        }

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", state));
        Assert.Equal(0, _oauth.Exchanges);
        Assert.Null(Stored(id).CodeVerifier);   // consumed: restoring the admin does not revive it
        Assert.Null(Stored(id).AccessToken);
    }

    [Fact]
    public async Task A_pending_authorization_from_before_the_upgrade_is_refused_and_consumed()
    {
        var (id, _, state) = await StartedAsync();
        await using (var db = Db())
        {
            // What a row written by the previous version holds: verifier and nonce, no initiator.
            var server = await db.McpServers.SingleAsync(s => s.McpServerId == id);
            var auth = McpAuthConfigCodec.Decrypt(server.AuthConfigEncrypted, Kit.Protector);
            auth.PendingInitiatedBy = null;
            server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, Kit.Protector);
            await db.SaveChangesAsync();
        }

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", state));
        Assert.Equal(0, _oauth.Exchanges);
        Assert.Null(Stored(id).CodeVerifier);
    }

    [Fact]
    public async Task A_stale_state_does_not_downgrade_a_healthy_server_or_touch_a_newer_pending_authorization()
    {
        var (id, admin, stale) = await StartedAsync();
        Assert.Contains("mcp_authorized=", await CallbackAsync(id, "code", stale));
        Assert.Equal(Integration.StatusHealthy, Status(id));

        // Replay after success.
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", stale, "access_denied"));
        Assert.Equal(Integration.StatusHealthy, Status(id));

        // A newer start, then the old state again: the newer pending authorization is left alone.
        await using (var db = Db())
            await Kit.Flow(db, _oauth, _dp).StartAsync(id, admin, Kit.Callback);
        var pending = Stored(id);
        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", stale));
        Assert.Equal(pending.CodeVerifier, Stored(id).CodeVerifier);
        Assert.Equal(pending.StateNonce, Stored(id).StateNonce);
        Assert.Equal(1, _oauth.Exchanges);
    }

    [Fact]
    public async Task Tokens_from_an_exchange_overtaken_by_a_new_start_are_dropped()
    {
        var (id, admin, state) = await StartedAsync();
        string? newerVerifier = null;
        _oauth.DuringExchange = async () =>
        {
            await using var db = Db();
            await Kit.Flow(db, _oauth, _dp).StartAsync(id, admin, Kit.Callback);
            newerVerifier = Kit.Stored(db, id).CodeVerifier;
        };

        Assert.EndsWith("mcp_error=invalid_callback", await CallbackAsync(id, "code", state));

        var stored = Stored(id);
        Assert.Null(stored.AccessToken);
        Assert.Equal(newerVerifier, stored.CodeVerifier);   // the newer start stands
    }

    [Fact]
    public async Task The_exchange_uses_the_claimed_verifier()
    {
        var (id, _, state) = await StartedAsync();
        var verifier = Stored(id).CodeVerifier;
        await CallbackAsync(id, "code", state);
        Assert.Equal(verifier, Assert.Single(_oauth.Verifiers));
    }
}
