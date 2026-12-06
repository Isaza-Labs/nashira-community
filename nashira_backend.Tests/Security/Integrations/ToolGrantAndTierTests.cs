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

    private static readonly string?[] Tiers = [null, ToolRiskTier.Read, ToolRiskTier.Write, ToolRiskTier.Destructive, ToolRiskTier.Blocked];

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

    // ── tiers (D4) ─────────────────────────────────────────────────────────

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
}
