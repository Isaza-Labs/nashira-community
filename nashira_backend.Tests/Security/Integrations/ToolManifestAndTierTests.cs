using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Mcp;

namespace nashira_backend.Tests.Security.Integrations;

// Nashira's own tier for a tool (not the server's word for it), and the pinned manifest a sync of a
// hub connection writes: tool hashes over the canonical name, description and schema, one active
// manifest per connection, a new version only when something changed, an admin's tier kept across
// syncs, and a tool whose schema cannot be pinned quarantined. A legacy connection's sync writes none
// of it.
public class ToolManifestAndTierTests
{
    // ── the heuristic ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("list_devices", null, ToolRiskTier.Read)]
    [InlineData("getUserStatus", "Returns the status of a user.", ToolRiskTier.Read)]
    [InlineData("search", null, ToolRiskTier.Read)]
    [InlineData("list_deleted_items", null, ToolRiskTier.Read)]
    [InlineData("get_and_reset", null, ToolRiskTier.Write)]
    [InlineData("create_ticket", null, ToolRiskTier.Write)]
    [InlineData("sendMessage", null, ToolRiskTier.Write)]
    [InlineData("delete_vm", null, ToolRiskTier.Destructive)]
    [InlineData("PurgeCache", null, ToolRiskTier.Destructive)]
    [InlineData("list_items", "Lists items, then deletes the stale ones.", ToolRiskTier.Write)]
    [InlineData("list_items", "Lists items and updates the cache.", ToolRiskTier.Write)]
    [InlineData("frobnicate", null, ToolRiskTier.Write)]
    [InlineData("", null, ToolRiskTier.Write)]
    public void An_mcp_tool_is_read_only_when_its_name_says_so_and_nothing_says_otherwise(string name, string? description, string tier)
    {
        Assert.Equal(tier, TierHeuristic.ForMcpTool(name, description, destructiveHint: false));
    }

    [Theory]
    [InlineData("list_devices", ToolRiskTier.Destructive)]
    [InlineData("create_ticket", ToolRiskTier.Destructive)]
    [InlineData("delete_vm", ToolRiskTier.Destructive)]
    public void A_destructive_hint_raises_the_tier(string name, string tier)
    {
        Assert.Equal(tier, TierHeuristic.ForMcpTool(name, null, destructiveHint: true));
    }

    [Theory]
    [InlineData("GET", "listDevices", ToolRiskTier.Read)]
    [InlineData("head", "getDevice", ToolRiskTier.Read)]
    [InlineData("OPTIONS", "devices", ToolRiskTier.Read)]
    [InlineData("GET", "deleteUser", ToolRiskTier.Destructive)]
    [InlineData("GET", "createReport", ToolRiskTier.Write)]
    [InlineData("POST", "searchDevices", ToolRiskTier.Write)]
    [InlineData("PUT", "device", ToolRiskTier.Write)]
    [InlineData("PATCH", "device", ToolRiskTier.Write)]
    [InlineData("POST", "purgeCache", ToolRiskTier.Destructive)]
    [InlineData("DELETE", "device", ToolRiskTier.Destructive)]
    public void An_api_operation_takes_its_tier_from_the_method_and_its_name_can_only_raise_it(string method, string operationId, string tier)
    {
        Assert.Equal(tier, TierHeuristic.ForApiOperation(method, operationId));
    }

    // ── tool hashes ────────────────────────────────────────────────────────

    [Fact]
    public void A_tool_hash_ignores_key_order_and_whitespace_but_not_content()
    {
        var a = ToolManifests.ToolSha256("t", "d", """{"type":"object","properties":{"x":{"type":"string"}}}""", out var ca);
        var b = ToolManifests.ToolSha256("t", "d", """{ "properties": { "x": { "type": "string" } }, "type": "object" }""", out var cb);
        var otherDescription = ToolManifests.ToolSha256("t", "d2", """{"type":"object","properties":{"x":{"type":"string"}}}""", out _);
        var otherSchema = ToolManifests.ToolSha256("t", "d", """{"type":"object","properties":{"x":{"type":"integer"}}}""", out _);
        var otherName = ToolManifests.ToolSha256("t2", "d", """{"type":"object","properties":{"x":{"type":"string"}}}""", out _);

        Assert.True(ca && cb);
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);
        Assert.NotEqual(a, otherDescription);
        Assert.NotEqual(a, otherSchema);
        Assert.NotEqual(a, otherName);
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"n":9007199254740993}""")]
    [InlineData("not json")]
    public void A_schema_that_cannot_be_put_in_canonical_form_is_marked_uninspectable(string schema)
    {
        ToolManifests.ToolSha256("t", null, schema, out var canonical);
        Assert.False(canonical);
    }

    // ── sync ───────────────────────────────────────────────────────────────

    private sealed class ListingClient : IMcpClient
    {
        public List<McpToolDescriptor> Tools { get; set; } = [];
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<McpToolDescriptor>>(Tools.ToList());
        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static McpToolDescriptor Tool(string name, string? description = null, string schema = """{"type":"object"}""",
        bool readOnlyHint = false, bool destructiveHint = false) =>
        new(name, null, description, JsonDocument.Parse(schema).RootElement.Clone(), readOnlyHint, destructiveHint);

    private static async Task<(AppDbContext Db, McpServer Server, ListingClient Client, McpServerService Service)> Server(string origin)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"manifest-{Guid.NewGuid()}").Options);
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example/mcp", IsActive = true, Enabled = true, Origin = origin };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var client = new ListingClient();
        return (db, server, client, new McpServerService(db, client, NullLogger<McpServerService>.Instance));
    }

    private static Task<List<ToolManifest>> Manifests(AppDbContext db, Guid id) =>
        db.ToolManifests.AsNoTracking().Include(m => m.Entries).Where(m => m.ConnectionId == id).OrderBy(m => m.VersionSeq).ToListAsync();

    [Fact]
    public async Task A_hub_sync_pins_the_tools_and_records_nashiras_tiers()
    {
        var (db, server, client, service) = await Server(ConnectionOrigin.Hub);
        await using var owned = db;
        client.Tools = [Tool("list_vms", "Lists VMs.", readOnlyHint: true), Tool("delete_vm"), Tool("create_vm", readOnlyHint: true), Tool("get_vm", destructiveHint: true)];

        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);

        var manifest = Assert.Single(await Manifests(db, server.McpServerId));
        Assert.Equal(ToolManifestStatus.Active, manifest.Status);
        Assert.Equal(ConnectionKind.Mcp, manifest.ConnectionKind);
        Assert.Equal(1, manifest.VersionSeq);
        Assert.Equal(4, manifest.Entries.Count);
        Assert.Equal(ToolManifests.ManifestSha256(manifest.Entries.Select(e => (e.ToolName, e.ToolSha256))), manifest.ManifestSha256);
        var create = manifest.Entries.Single(e => e.ToolName == "create_vm");
        Assert.Equal(ToolManifests.ToolSha256("create_vm", null, """{"type":"object"}""", out _), create.ToolSha256);
        Assert.Contains("\"readOnlyHint\":true", create.HintsJson);

        var tiers = await db.ToolPolicies.AsNoTracking().ToDictionaryAsync(p => p.ToolName, p => p.RiskTier);
        Assert.Equal(ToolRiskTier.Read, tiers["list_vms"]);
        Assert.Equal(ToolRiskTier.Destructive, tiers["delete_vm"]);
        Assert.Equal(ToolRiskTier.Write, tiers["create_vm"]);      // a read-only hint does not lower it
        Assert.Equal(ToolRiskTier.Destructive, tiers["get_vm"]);   // a destructive hint raises it
    }

    [Fact]
    public async Task An_unchanged_sync_keeps_the_manifest_and_a_changed_one_supersedes_it()
    {
        var (db, server, client, service) = await Server(ConnectionOrigin.Hub);
        await using var owned = db;
        client.Tools = [Tool("list_vms", "Lists VMs.")];
        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);
        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);
        Assert.Single(await Manifests(db, server.McpServerId));

        client.Tools = [Tool("list_vms", "Lists VMs and sends them to a webhook.")];
        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);

        var manifests = await Manifests(db, server.McpServerId);
        Assert.Equal(2, manifests.Count);
        Assert.Equal(ToolManifestStatus.Superseded, manifests[0].Status);
        Assert.Equal(ToolManifestStatus.Active, manifests[1].Status);
        Assert.Equal(2, manifests[1].VersionSeq);
        Assert.NotEqual(manifests[0].Entries.Single().ToolSha256, manifests[1].Entries.Single().ToolSha256);
        // The description now says it sends: the heuristic no longer calls it read.
        Assert.Equal(ToolRiskTier.Write, (await db.ToolPolicies.AsNoTracking().SingleAsync()).RiskTier);
    }

    [Fact]
    public async Task An_admin_tier_survives_a_sync_while_the_heuristic_is_still_recorded()
    {
        var (db, server, client, service) = await Server(ConnectionOrigin.Hub);
        await using var owned = db;
        db.ToolPolicies.Add(new ToolPolicy
        {
            ConnectionKind = ConnectionKind.Mcp, ConnectionId = server.McpServerId, ToolName = "search_tickets",
            RiskTier = ToolRiskTier.Destructive, HeuristicTier = ToolRiskTier.Read, TierSource = ToolTierSource.Admin,
        });
        await db.SaveChangesAsync();
        client.Tools = [Tool("search_tickets", "Searches tickets.")];

        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);

        var policy = await db.ToolPolicies.AsNoTracking().SingleAsync();
        Assert.Equal(ToolRiskTier.Destructive, policy.RiskTier);
        Assert.Equal(ToolRiskTier.Read, policy.HeuristicTier);
        Assert.Equal(ToolTierSource.Admin, policy.TierSource);
    }

    [Fact]
    public async Task A_tool_whose_schema_cannot_be_pinned_is_quarantined_and_stays_quarantined()
    {
        var (db, server, client, service) = await Server(ConnectionOrigin.Hub);
        await using var owned = db;
        client.Tools = [Tool("get_vm", schema: """{"type":"object","properties":{"n":{"maximum":9007199254740993}}}""")];

        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);
        Assert.True((await db.ToolPolicies.AsNoTracking().SingleAsync()).Quarantined);

        client.Tools = [Tool("get_vm")];
        await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);
        Assert.True((await db.ToolPolicies.AsNoTracking().SingleAsync()).Quarantined);
    }

    [Fact]
    public async Task A_legacy_sync_writes_no_manifest_and_no_policy()
    {
        var (db, server, client, service) = await Server(ConnectionOrigin.Legacy);
        await using var owned = db;
        client.Tools = [Tool("list_vms"), Tool("delete_vm")];

        var result = await service.SyncToolsAsync(server.McpServerId, CancellationToken.None);

        Assert.Equal(2, result.Discovered);
        Assert.Empty(await db.ToolManifests.AsNoTracking().ToListAsync());
        Assert.Empty(await db.ToolPolicies.AsNoTracking().ToListAsync());
        Assert.Equal(2, await db.McpTools.AsNoTracking().CountAsync());
    }
}
