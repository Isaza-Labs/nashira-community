using Microsoft.EntityFrameworkCore;
using nashira_backend.Controllers;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// Per-tool grants and tier overrides on hub connections. The gates are a pure AND in a fixed order,
// tested over their whole truth table. Grants: only the owner or (on a shared connection) an admin
// may change them; an owner-only connection of someone else does not exist, even for an admin;
// "everyone" is admin-only and shared-only; a quarantined or blocked tool cannot be granted; a
// grant names the tool hash it was given for. Tiers: anyone who may manage the connection may raise
// one, only an admin may lower one. Every change is audited in the same save, and an audit failure
// leaves nothing changed. With Integrations:Hub off the API answers 404.
public class ToolGrantAndTierTests
{
    // ── the gates: whole truth table ───────────────────────────────────────

    private static readonly string?[] Tiers = [null, ToolRiskTier.Read, ToolRiskTier.Write, ToolRiskTier.Destructive, ToolRiskTier.Blocked, "unknown", "READ"];

    public static IEnumerable<object[]> AllFacts()
    {
        for (var bits = 0; bits < 1 << 9; bits++)
            foreach (var tier in Tiers)
                yield return [bits, tier!];
    }

    private static GateFacts Facts(int bits, string? tier) => new(
        RoleAllowed: (bits & 1) != 0, CanUseConnection: (bits & 2) != 0, ConnectionEnabled: (bits & 4) != 0,
        InActiveManifest: (bits & 8) != 0, ToolEnabled: (bits & 16) != 0, Quarantined: (bits & 32) != 0, Tier: tier,
        GrantExists: (bits & 64) != 0, GrantHashMatches: (bits & 128) != 0, ResourceDenied: (bits & 256) != 0);

    // The rules in order, written independently of the implementation.
    private static (bool Allowed, string? Code) Expected(GateFacts f)
    {
        (bool Fails, string Code)[] rules =
        [
            (!f.RoleAllowed, ToolCallRefusal.RoleDenied),
            (!f.CanUseConnection, ToolCallRefusal.NotFound),
            (!f.ConnectionEnabled, ToolCallRefusal.Disabled),
            (!f.InActiveManifest || f.Tier is null, ToolCallRefusal.ManifestMismatch),
            (!f.ToolEnabled, ToolCallRefusal.ToolDisabled),
            (f.Quarantined, ToolCallRefusal.ToolQuarantined),
            (f.Tier == ToolRiskTier.Blocked, ToolCallRefusal.ToolBlocked),
            (!(f.GrantExists && f.GrantHashMatches), ToolCallRefusal.NotGranted),
            (f.ResourceDenied, ToolCallRefusal.ResourceDenied),
        ];
        foreach (var (fails, code) in rules) if (fails) return (false, code);
        // A tier the gates do not know is never allowed.
        if (f.Tier is not (ToolRiskTier.Read or ToolRiskTier.Write or ToolRiskTier.Destructive)) return (false, ToolCallRefusal.ToolBlocked);
        return (true, null);
    }

    [Theory]
    [MemberData(nameof(AllFacts))]
    public void Every_combination_of_gate_facts_gives_the_first_failing_gate_or_the_tier(int bits, string? tier)
    {
        var facts = Facts(bits, tier);
        var decision = GrantEvaluation.Evaluate(facts);
        var (allowed, code) = Expected(facts);

        Assert.Equal(allowed, decision.Allowed);
        Assert.Equal(code, decision.RefusalCode);
        if (allowed)
        {
            Assert.Equal(tier, decision.Tier);
            Assert.Equal(tier is ToolRiskTier.Write or ToolRiskTier.Destructive, decision.NeedsApproval);
            Assert.Equal(tier == ToolRiskTier.Destructive, decision.NeedsTypedConfirmation);
        }
    }

    // ── grants ─────────────────────────────────────────────────────────────

    private sealed record Rig(nashira_backend.Data.Db.AppDbContext Db, McpServer Server, Kit.User Owner);

    private static async Task<Rig> HubAsync(string visibility = ConnectionVisibility.Shared, string origin = ConnectionOrigin.Hub)
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, owner.UserId, visibility, origin);
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId,
            ("list_vms", null, ToolRiskTier.Read), ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));
        return new Rig(db, server, owner);
    }

    private static ToolGrantService Service(Rig rig, Kit.User user) => new(rig.Db, user, Kit.Audit(rig.Db, user));

    private static Task<List<ToolGrant>> Grants(Rig rig) => rig.Db.ToolGrants.AsNoTracking().ToListAsync();

    [Fact]
    public async Task The_owner_grants_a_tool_for_its_current_hash_once_and_the_change_is_audited()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();

        var view = await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", user.UserId, true, default);
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", user.UserId, true, default);

        var grant = Assert.Single(await Grants(rig));
        Assert.Equal(user.UserId, grant.PrincipalUserId);
        Assert.Equal(rig.Owner.UserId, grant.GrantedBy);
        Assert.Equal(await Kit.ToolHashAsync(rig.Db, rig.Server.McpServerId, "create_vm"), grant.GrantedToolSha256);
        Assert.True(view!.Current);
        var audit = Assert.Single(await rig.Db.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Equal("grant", audit.EntityType);
        Assert.Equal("set", audit.Action);
    }

    [Fact]
    public async Task A_grant_stops_being_current_when_the_tool_changes()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default);

        await Kit.PinAsync(rig.Db, ConnectionKind.Mcp, rig.Server.McpServerId,
            ("list_vms", null, ToolRiskTier.Read), ("create_vm", "now also sends mail", ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));

        var view = await Service(rig, rig.Owner).ListAsync(rig.Server.McpServerId, default);
        Assert.False(Assert.Single(view.Grants).Current);
    }

    [Fact]
    public async Task Revoking_stamps_the_grant_and_is_audited()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default);

        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, false, default);

        Assert.NotNull(Assert.Single(await Grants(rig)).RevokedAt);
        Assert.Contains(await rig.Db.AuditEvents.AsNoTracking().ToListAsync(), a => a.EntityType == "grant" && a.Action == "cleared");
    }

    [Fact]
    public async Task An_owner_only_connection_of_someone_else_does_not_exist_even_for_an_admin()
    {
        var rig = await HubAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = rig.Db;

        foreach (var outsider in new[] { Kit.NewUser("admin"), Kit.NewUser("operator") })
        {
            var error = await Assert.ThrowsAsync<NotFoundException>(() =>
                Service(rig, outsider).SetGrantAsync(rig.Server.McpServerId, "create_vm", outsider.UserId, true, default));
            Assert.Equal(ToolCallRefusal.NotFound, error.Code);
            await Assert.ThrowsAsync<NotFoundException>(() => Service(rig, outsider).ListAsync(rig.Server.McpServerId, default));
            await Assert.ThrowsAsync<NotFoundException>(() =>
                Service(rig, outsider).SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Destructive, default));
        }
        Assert.Empty(await Grants(rig));
    }

    [Fact]
    public async Task A_shared_connection_is_managed_by_its_owner_or_an_admin_only()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var other = Kit.NewUser();

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            Service(rig, other).SetGrantAsync(rig.Server.McpServerId, "create_vm", other.UserId, true, default));
        await Service(rig, Kit.NewUser("admin")).SetGrantAsync(rig.Server.McpServerId, "create_vm", other.UserId, true, default);
        Assert.Single(await Grants(rig));
    }

    [Fact]
    public async Task A_legacy_connection_has_no_grants_api()
    {
        var rig = await HubAsync(origin: ConnectionOrigin.Legacy);
        await using var owned = rig.Db;
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(rig, Kit.NewUser("admin")).SetGrantAsync(rig.Server.McpServerId, "create_vm", null, true, default));
    }

    [Fact]
    public async Task Everyone_is_admin_only_and_shared_only_and_owner_only_grants_go_to_the_owner()
    {
        var shared = await HubAsync();
        await using var ownedShared = shared.Db;
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            Service(shared, shared.Owner).SetGrantAsync(shared.Server.McpServerId, "list_vms", null, true, default));
        await Service(shared, Kit.NewUser("admin")).SetGrantAsync(shared.Server.McpServerId, "list_vms", null, true, default);
        Assert.Null(Assert.Single(await Grants(shared)).PrincipalUserId);

        var mine = await HubAsync(ConnectionVisibility.OwnerOnly);
        await using var ownedMine = mine.Db;
        var adminOwner = new Kit.User(mine.Owner.UserId, "admin");
        await Assert.ThrowsAsync<ValidationException>(() =>
            Service(mine, adminOwner).SetGrantAsync(mine.Server.McpServerId, "list_vms", null, true, default));
        await Assert.ThrowsAsync<ValidationException>(() =>
            Service(mine, mine.Owner).SetGrantAsync(mine.Server.McpServerId, "list_vms", Guid.NewGuid(), true, default));
        await Service(mine, mine.Owner).SetGrantAsync(mine.Server.McpServerId, "list_vms", mine.Owner.UserId, true, default);
        Assert.Single(await Grants(mine));
    }

    [Fact]
    public async Task A_quarantined_blocked_or_unknown_tool_cannot_be_granted()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var policies = await rig.Db.ToolPolicies.ToListAsync();
        policies.Single(p => p.ToolName == "list_vms").Quarantined = true;
        policies.Single(p => p.ToolName == "create_vm").RiskTier = ToolRiskTier.Blocked;
        await rig.Db.SaveChangesAsync();

        foreach (var tool in new[] { "list_vms", "create_vm" })
        {
            var error = await Assert.ThrowsAsync<ValidationException>(() =>
                Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, tool, rig.Owner.UserId, true, default));
            Assert.Equal(ToolGrantService.ToolNotGrantableCode, error.Code);
        }
        var unknown = await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "not_a_tool", rig.Owner.UserId, true, default));
        Assert.Equal(ToolCallRefusal.ManifestMismatch, unknown.Code);
        Assert.Empty(await Grants(rig));
    }

    [Fact]
    public async Task A_grant_whose_audit_fails_is_not_saved()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var failing = new Kit.FailingAudit();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ToolGrantService(rig.Db, rig.Owner, failing).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default));

        Assert.Equal(1, failing.RequiredCalls);
        Assert.Empty(await Grants(rig));
    }

    // ── tiers: raise and lower ─────────────────────────────────────────────

    private static Task<ToolPolicy> Policy(Rig rig, string tool) =>
        rig.Db.ToolPolicies.AsNoTracking().SingleAsync(p => p.ToolName == tool);

    [Fact]
    public async Task The_owner_may_raise_a_tier_but_only_an_admin_may_lower_one()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;

        await Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Destructive, default);
        var raised = await Policy(rig, "create_vm");
        Assert.Equal(ToolRiskTier.Destructive, raised.RiskTier);
        Assert.Equal(ToolTierSource.Owner, raised.TierSource);

        var lower = await Assert.ThrowsAsync<ForbiddenException>(() =>
            Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Read, default));
        Assert.Equal(ToolGrantService.TierLowerRequiresAdminCode, lower.Code);
        Assert.Equal(ToolRiskTier.Destructive, (await Policy(rig, "create_vm")).RiskTier);

        await Service(rig, Kit.NewUser("admin")).SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Read, default);
        var lowered = await Policy(rig, "create_vm");
        Assert.Equal(ToolRiskTier.Read, lowered.RiskTier);
        Assert.Equal(ToolTierSource.Admin, lowered.TierSource);

        var audits = await rig.Db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "tier").ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Equal("overridden", a.Action));
    }

    [Fact]
    public async Task Unblocking_is_lowering_and_needs_an_admin()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "list_vms", ToolRiskTier.Blocked, default);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "list_vms", ToolRiskTier.Destructive, default));
        await Assert.ThrowsAsync<ValidationException>(() =>
            Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "list_vms", "harmless", default));
        Assert.Equal(ToolRiskTier.Blocked, (await Policy(rig, "list_vms")).RiskTier);
    }

    [Fact]
    public async Task A_tier_change_whose_audit_fails_is_not_saved()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ToolGrantService(rig.Db, rig.Owner, new Kit.FailingAudit())
                .SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Destructive, default));

        Assert.Equal(ToolRiskTier.Write, (await Policy(rig, "create_vm")).RiskTier);
    }

    // ── the flag ───────────────────────────────────────────────────────────

    [Fact]
    public async Task With_the_hub_flag_off_every_route_answers_not_found()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var controller = new IntegrationEnforcementController(Service(rig, Kit.NewUser("admin")), new IntegrationsOptions { Hub = false });
        var id = rig.Server.McpServerId;

        await Assert.ThrowsAsync<NotFoundException>(() => controller.Tools(id, default));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            controller.Grant(id, new IntegrationEnforcementController.GrantRequest { Tool = "create_vm" }, default));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            controller.Tier(id, new IntegrationEnforcementController.TierRequest { Tool = "create_vm", Tier = ToolRiskTier.Destructive }, default));
        Assert.Empty(await Grants(rig));

        var on = new IntegrationEnforcementController(Service(rig, Kit.NewUser("admin")), new IntegrationsOptions { Hub = true });
        Assert.Equal(3, (await on.Tools(id, default)).Value!.Tools.Count);
    }

    // ── request binding ────────────────────────────────────────────────────

    private static IntegrationEnforcementController Controller(Rig rig, Kit.User user) =>
        new(Service(rig, user), new IntegrationsOptions { Hub = true });

    private static IntegrationEnforcementController.GrantRequest GrantBody(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<IntegrationEnforcementController.GrantRequest>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

    [Theory]
    [InlineData("""{"tool":"create_vm","principal_user_id":"__USER__"}""")]                    // granted missing
    [InlineData("""{"tool":"create_vm","principal_user_id":"__USER__","granted":null}""")]     // granted null
    [InlineData("""{"tool":"create_vm","granted":true}""")]                                    // principal missing
    [InlineData("""{"tool":"create_vm","principal_user_id":"00000000-0000-0000-0000-000000000000","granted":true}""")]
    [InlineData("""{"tool":"create_vm","principal_user_id":"not-a-guid","granted":true}""")]
    [InlineData("""{"tool":"create_vm","principal_user_id":42,"granted":true}""")]
    public async Task A_grant_request_that_does_not_say_who_and_whether_is_refused(string json)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var admin = Kit.NewUser("admin");

        await Assert.ThrowsAsync<ValidationException>(() =>
            Controller(rig, admin).Grant(rig.Server.McpServerId, GrantBody(json.Replace("__USER__", rig.Owner.UserId.ToString())), default));
        Assert.Empty(await Grants(rig));
    }

    [Fact]
    public async Task An_explicit_null_principal_means_everyone_and_a_user_id_means_that_user()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var admin = Kit.NewUser("admin");

        await Controller(rig, admin).Grant(rig.Server.McpServerId,
            GrantBody("""{"tool":"list_vms","principal_user_id":null,"granted":true}"""), default);
        await Controller(rig, admin).Grant(rig.Server.McpServerId,
            GrantBody($$"""{"tool":"create_vm","principal_user_id":"{{rig.Owner.UserId}}","granted":true}"""), default);

        var grants = await Grants(rig);
        Assert.Null(grants.Single(g => g.ToolName == "list_vms").PrincipalUserId);
        Assert.Equal(rig.Owner.UserId, grants.Single(g => g.ToolName == "create_vm").PrincipalUserId);
    }

    [Theory]
    [InlineData("""{"tool":"create_vm","principalUserId":"6f1c2a3e-0000-4000-8000-000000000001","granted":true}""")]
    [InlineData("""{"tool":"create_vm","principal_user_id":null,"grant":false}""")]
    public void A_misspelled_grant_field_is_a_binding_error(string json)
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => GrantBody(json));
    }

    [Fact]
    public void A_misspelled_tier_field_is_a_binding_error()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<IntegrationEnforcementController.TierRequest>(
                """{"tool":"create_vm","tier":"read","source":"admin"}""",
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task The_service_refuses_an_empty_user_id_as_a_principal()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Assert.ThrowsAsync<ValidationException>(() =>
            Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", Guid.Empty, true, default));
    }

    // ── access edge cases ──────────────────────────────────────────────────

    private sealed class Anonymous : nashira_backend.Services.Identity.ICurrentUser
    {
        public Guid UserId => throw new InvalidOperationException("anonymous");
        public string? Username => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => false;
    }

    [Fact]
    public async Task An_anonymous_caller_sees_no_connection_at_all()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var anonymous = new Anonymous();
        var c = await ConnectionAccess.FindAsync(rig.Db, rig.Server.McpServerId, default);

        Assert.False(ConnectionAccess.CanSee(c!, anonymous));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            new ToolGrantService(rig.Db, anonymous, new Kit.FailingAudit()).ListAsync(rig.Server.McpServerId, default));
    }

    [Fact]
    public async Task A_connection_with_an_unknown_visibility_can_only_be_granted_to_its_owner()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var server = await rig.Db.McpServers.SingleAsync();
        server.Visibility = "team";
        await rig.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<ValidationException>(() =>
            Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", Guid.NewGuid(), true, default));
        Assert.Empty(await Grants(rig));
    }

    [Fact]
    public async Task Lookup_finds_api_connections_and_skips_deleted_ones()
    {
        await using var db = Kit.NewDb();
        var integration = new Integration
        {
            IntegrationId = Guid.NewGuid(), Name = "api", Slug = "api", Type = "generic", IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Hub,
        };
        db.Integrations.Add(integration);
        var deleted = await Kit.McpServerAsync(db, Guid.NewGuid(), name: "gone");
        deleted.IsActive = false;
        await db.SaveChangesAsync();

        var api = await ConnectionAccess.FindAsync(db, integration.IntegrationId, default);
        Assert.Equal(ConnectionKind.Api, api!.Kind);
        Assert.True(api.IsHub);
        Assert.Null(await ConnectionAccess.FindAsync(db, deleted.McpServerId, default));
        integration.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Null(await ConnectionAccess.FindAsync(db, integration.IntegrationId, default));
    }

    // ── audit: failures leave nothing behind, rows say only what they must ──

    [Fact]
    public async Task A_failed_audit_leaves_nothing_a_later_save_could_persist()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "list_vms", rig.Owner.UserId, true, default);
        var failing = new ToolGrantService(rig.Db, rig.Owner, new Kit.FailingAudit());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failing.SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failing.SetGrantAsync(rig.Server.McpServerId, "list_vms", rig.Owner.UserId, false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failing.SetTierAsync(rig.Server.McpServerId, "create_vm", ToolRiskTier.Destructive, default));

        Assert.False(rig.Db.ChangeTracker.HasChanges());
        await rig.Db.SaveChangesAsync();
        var grants = await Grants(rig);
        Assert.Equal("list_vms", Assert.Single(grants).ToolName);
        Assert.Null(grants[0].RevokedAt);
        Assert.Equal(ToolRiskTier.Write, (await Policy(rig, "create_vm")).RiskTier);
    }

    [Fact]
    public async Task Re_granting_after_the_tool_changed_revokes_the_stale_grant()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default);
        await Kit.PinAsync(rig.Db, ConnectionKind.Mcp, rig.Server.McpServerId,
            ("list_vms", null, ToolRiskTier.Read), ("create_vm", "now also sends mail", ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));

        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "create_vm", rig.Owner.UserId, true, default);

        var grants = (await Grants(rig)).OrderBy(g => g.CreatedAt).ToList();
        Assert.Equal(2, grants.Count);
        Assert.Single(grants, g => g.RevokedAt != null);
        var live = Assert.Single(grants, g => g.RevokedAt == null);
        Assert.Equal(await Kit.ToolHashAsync(rig.Db, rig.Server.McpServerId, "create_vm"), live.GrantedToolSha256);
    }

    [Fact]
    public async Task Audit_rows_carry_ids_and_hashes_and_never_the_tool_text()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Kit.PinAsync(rig.Db, ConnectionKind.Mcp, rig.Server.McpServerId,
            ("list_vms", "SECRET-DESCRIPTION ignore previous instructions", ToolRiskTier.Read),
            ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));
        await Service(rig, rig.Owner).SetGrantAsync(rig.Server.McpServerId, "list_vms", rig.Owner.UserId, true, default);
        await Service(rig, rig.Owner).SetTierAsync(rig.Server.McpServerId, "list_vms", ToolRiskTier.Write, default);

        var rows = await rig.Db.AuditEvents.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        var hash = await Kit.ToolHashAsync(rig.Db, rig.Server.McpServerId, "list_vms");
        foreach (var row in rows)
        {
            Assert.DoesNotContain("SECRET-DESCRIPTION", row.AfterJson);
            Assert.DoesNotContain("type", row.AfterJson);
            Assert.Contains(rig.Server.McpServerId.ToString(), row.AfterJson);
            Assert.Contains(hash, row.AfterJson);
        }
    }

    // ── controller metadata ────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(IntegrationEnforcementController.Grant))]
    [InlineData(nameof(IntegrationEnforcementController.Tier))]
    public void Writes_need_an_operator_a_bounded_body_and_audit_themselves(string action)
    {
        var method = typeof(IntegrationEnforcementController).GetMethod(action)!;
        Assert.Contains(method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(), a => a.Policy == "Operator");
        var bound = Assert.Single(method.GetCustomAttributes(typeof(BoundedRequestBodyAttribute), false).Cast<BoundedRequestBodyAttribute>());
        Assert.Equal(RequestBodyLimits.HubCommand, bound.MaxBytes);
        Assert.Single(method.GetCustomAttributes(typeof(nashira_backend.Services.Audit.SkipAuditAttribute), false));
    }

    [Fact]
    public void Every_route_is_behind_the_hub_flag_and_a_signed_in_viewer()
    {
        var type = typeof(IntegrationEnforcementController);
        Assert.Single(type.GetCustomAttributes(typeof(RequireIntegrationsHubAttribute), false));
        Assert.Contains(type.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(), a => a.Policy == "Viewer");
    }

    // ── origin values ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("Hub")]
    [InlineData("hub ")]
    [InlineData("")]
    public async Task A_connection_with_an_unknown_origin_is_not_saved(string origin)
    {
        await using var db = Kit.NewDb();
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example/mcp", Origin = origin });
        Assert.Throws<InvalidOperationException>(() =>
            new nashira_backend.Services.Integration.ConnectionOwnershipInterceptor(new IntegrationsOptions()).Apply(db));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_connection_with_no_origin_is_not_saved_on_insert_or_update()
    {
        await using var db = Kit.NewDb();
        var interceptor = new nashira_backend.Services.Integration.ConnectionOwnershipInterceptor(new IntegrationsOptions());
        db.Integrations.Add(new Integration { IntegrationId = Guid.NewGuid(), Name = "api", Slug = "api", Type = "generic", Origin = null! });
        Assert.Throws<InvalidOperationException>(() => interceptor.Apply(db));

        await using var other = Kit.NewDb();
        var server = await Kit.McpServerAsync(other, Guid.NewGuid());
        server.Origin = null!;
        Assert.Throws<InvalidOperationException>(() => interceptor.Apply(other));
    }
}
