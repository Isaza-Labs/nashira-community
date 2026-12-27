using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// Every refusal search walks an exception graph the same way, with the same limits (ExceptionGraph):
// the egress search, the redirect search and the interrupted-check search. So for a graph that holds
// none of their markers they agree exactly on whether it was searched in full. The consumers that
// store or return a failure's text (MCP sync and health, the OAuth callback) ask the egress search
// first; when the graph could not be searched in full they store fixed text with a final code, never
// the failure's own message (which names host:port), and the OAuth callback does not ask for
// authorization again.
public class ExceptionGraphAgreementTests
{
    private const string Secret = "secret-mcp.internal.example";
    private static string HostPort => $"Connection refused ({Secret}:8443)";

    // `levels` wrappers around a leaf: the leaf is on level `levels`. Every message names the host.
    private static Exception Chain(int levels)
    {
        Exception e = new HttpRequestException(HostPort);
        for (var i = 0; i < levels; i++) e = new HttpRequestException(HostPort, e);
        return e;
    }

    // One exception that many links lead to, reached first deep and then again from level 1, where it
    // is searched again: within the depth limit everywhere, but the repeated links add up.
    private static Exception SharedRevisit(int wraps, int repeats)
    {
        var leaf = new HttpRequestException(HostPort);
        var shared = new AggregateException(HostPort, Enumerable.Repeat<Exception>(leaf, repeats));
        Exception deep = shared;
        for (var i = 0; i < wraps; i++) deep = new HttpRequestException(HostPort, deep);
        return new AggregateException(HostPort, deep, shared);
    }

    private static IEnumerable<(string Name, Exception Graph)> Shapes()
    {
        for (var levels = 0; levels <= 12; levels++) yield return ($"chain {levels}", Chain(levels));
        for (var levels = 0; levels <= 10; levels++)
        {
            Exception nested = new HttpRequestException(HostPort);
            for (var i = 0; i < levels; i++) nested = new AggregateException(new TimeoutException("sibling"), nested);
            yield return ($"nested aggregates {levels}", nested);
        }
        foreach (var width in new[] { 1, 10, 62, 63, 64, 65, 100, 255, 256, 257, 300 })
            yield return ($"wide {width}", new AggregateException(Enumerable.Range(0, width).Select(i => new IOException($"e{i}"))));
        foreach (var repeats in new[] { 10, 128, 254, 255, 256, 257, 1000 })
            yield return ($"repeated {repeats}", new AggregateException(Enumerable.Repeat<Exception>(new IOException("same"), repeats)));
        foreach (var wraps in new[] { 0, 1, 3, 6, 7, 8 })
        foreach (var repeats in new[] { 50, 120, 127, 128, 150, 200 })
            yield return ($"shared revisit {wraps}/{repeats}", SharedRevisit(wraps, repeats));
        yield return ("distinct pairs", new AggregateException(Enumerable.Range(0, 40).Select(i => new InvalidOperationException($"w{i}", new IOException($"e{i}")))));
    }

    private static bool EgressIncomplete(Exception g) => EgressRefusedException.Find(g) is { Reason: EgressRefusedException.IncompleteReason };

    [Fact]
    public void The_egress_and_redirect_searches_agree_on_whether_a_graph_was_searched_in_full()
    {
        var disagreements = new List<string>();
        foreach (var (name, graph) in Shapes())
        {
            var egress = EgressRefusedException.Find(graph);
            var redirect = RedirectRefusedException.Search(graph);
            var interrupted = RedirectRefusedException.FromInterruptedCheck(graph, CancellationToken.None);

            if (egress is not null && egress.Reason != EgressRefusedException.IncompleteReason)
                disagreements.Add($"{name}: egress found a refusal that is not there");
            if (redirect.Outcome == RedirectSearchOutcome.Found)
                disagreements.Add($"{name}: redirect found a refusal that is not there");
            var egressIncomplete = egress is not null;
            if (egressIncomplete != redirect.IsIncomplete)
                disagreements.Add($"{name}: egress incomplete={egressIncomplete}, redirect {redirect.Outcome}");
            if (egressIncomplete != (interrupted is not null))
                disagreements.Add($"{name}: egress incomplete={egressIncomplete}, interrupted-check search {(interrupted is null ? "finished" : "incomplete")}");
        }
        Assert.Empty(disagreements);
    }

    [Fact]
    public void Eight_levels_are_searched_by_both_and_a_leaf_on_level_eight_is_past_both()
    {
        Assert.Equal(8, EgressRefusedException.MaxSearchDepth);
        Assert.Equal(EgressRefusedException.MaxSearchDepth, RedirectRefusedException.MaxSearchDepth);

        Assert.Null(EgressRefusedException.Find(Chain(7)));
        Assert.Equal(RedirectSearchOutcome.NotFound, RedirectRefusedException.Search(Chain(7)).Outcome);

        Assert.True(EgressIncomplete(Chain(8)));
        Assert.True(RedirectRefusedException.Search(Chain(8)).IsIncomplete);

        // A refusal on level 7 is found by each search; one on level 8 by neither (both incomplete).
        Exception Above(Exception leaf, int levels) { for (var i = 0; i < levels; i++) leaf = new IOException("wrap", leaf); return leaf; }
        var egress = new EgressRefusedException("loopback");
        var redirect = new RedirectRefusedException(302);
        Assert.Same(egress, EgressRefusedException.Find(Above(egress, 7)));
        Assert.Same(redirect, RedirectRefusedException.Search(Above(redirect, 7)).Refusal);
        Assert.True(EgressIncomplete(Above(egress, 8)));
        Assert.True(RedirectRefusedException.Search(Above(redirect, 8)).IsIncomplete);
    }

    [Fact]
    public void A_shared_exception_searched_again_from_a_shallower_path_spends_the_same_links_in_both_searches()
    {
        // 3 wrappers, then 150 links followed twice: over the link budget for both, though no level is deep.
        var graph = SharedRevisit(3, 150);
        Assert.True(RedirectRefusedException.Search(graph).IsIncomplete);
        Assert.True(EgressIncomplete(graph));
    }

    // ── consumers ─────────────────────────────────────────────────────────

    public static TheoryData<string> UninspectableGraphs() => new() { "chain 8", "shared revisit" };

    private static Exception Graph(string shape) => shape == "chain 8" ? Chain(8) : SharedRevisit(3, 150);

    private sealed class FailingMcpClient(Exception error) : IMcpClient
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            Task.FromException<IReadOnlyList<McpToolDescriptor>>(error);
        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct) =>
            Task.FromException<McpCallResult>(error);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"graph-agreement-{Guid.NewGuid()}").Options);

    private static async Task<(AppDbContext Db, Guid Id, McpServerService Service)> Service(string shape)
    {
        var db = NewDb();
        var id = Guid.NewGuid();
        db.McpServers.Add(new McpServer
        {
            McpServerId = id, Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            Status = IntegrationEntity.StatusHealthy,
        });
        await db.SaveChangesAsync();
        return (db, id, new McpServerService(db, new FailingMcpClient(Graph(shape)), NullLogger<McpServerService>.Instance));
    }

    [Theory]
    [MemberData(nameof(UninspectableGraphs))]
    public async Task Mcp_sync_stores_and_returns_fixed_text_with_a_final_code_for_a_graph_it_cannot_search_in_full(string shape)
    {
        var (db, id, service) = await Service(shape);
        await using var _ = db;

        var error = await Assert.ThrowsAsync<ValidationException>(() => service.SyncToolsAsync(id, CancellationToken.None));

        Assert.Equal(EgressRefusedException.Code, error.Code);
        Assert.DoesNotContain(Secret, error.Message);
        Assert.Contains(EgressRefusedException.FinalMessage, error.Message);
        var stored = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(EgressRefusedException.FinalMessage, stored.LastCheckError);
    }

    [Theory]
    [MemberData(nameof(UninspectableGraphs))]
    public async Task Mcp_health_stores_and_returns_fixed_text_with_a_final_code_for_a_graph_it_cannot_search_in_full(string shape)
    {
        var (db, id, service) = await Service(shape);
        await using var _ = db;

        var result = await service.CheckAsync(id, CancellationToken.None);

        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(EgressRefusedException.FinalMessage, result.Error);
        var stored = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(EgressRefusedException.FinalMessage, stored.LastCheckError);
        Assert.DoesNotContain(Secret, stored.LastCheckError);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : System.Text.Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : System.Text.Encoding.UTF8.GetString(ciphertext);
    }

    // The token exchange fails with the given graph; nothing else is reached.
    private sealed class FailingExchange(Exception error) : IMcpOAuthService
    {
        public Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default) =>
            Task.FromResult(new McpOAuthMetadata(null, "https://as.example.test/token", null, []));
        public Task<McpOAuthTokens> ExchangeCodeAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth,
            string code, string codeVerifier, string redirectUri, CancellationToken ct = default) =>
            Task.FromException<McpOAuthTokens>(error);
        public Task<(string clientId, string? clientSecret)> RegisterClientAsync(McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> ClientCredentialsAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpOAuthTokens> RefreshAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public (string verifier, string challenge) GeneratePkce() => throw new NotSupportedException();
        public string GenerateNonce() => throw new NotSupportedException();
    }

    [Theory]
    [MemberData(nameof(UninspectableGraphs))]
    public async Task The_oauth_callback_does_not_ask_for_authorization_again_for_a_graph_it_cannot_search_in_full(string shape)
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
                CodeVerifier = "verifier", StateNonce = "nonce", RedirectUri = "https://app.example.test/callback",
                PendingInitiatedBy = OAuthInitiator.AdminId,
            }, protector),
        };
        OAuthInitiator.Bind(server, protector);
        OAuthInitiator.AddAdmin(db);
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var dp = new EphemeralDataProtectionProvider();
        var state = dp.CreateProtector("nashira.mcp.oauth-state").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(new { s = server.McpServerId.ToString(), n = "nonce" }), TimeSpan.FromMinutes(5));
        var flow = new McpOAuthFlowService(db, new FailingExchange(Graph(shape)), protector, dp,
            new ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance);

        var url = await flow.HandleCallbackAsync(server.McpServerId, "code", state, null, "https://app.example.test/callback", CancellationToken.None);

        Assert.Contains($"mcp_error={EgressRefusedException.Code}", url);
        Assert.DoesNotContain("exchange_failed", url);
        Assert.DoesNotContain("secret", url);
        Assert.False(db.ChangeTracker.HasChanges());   // needs_authorization was not set, not even unsaved
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }
}
