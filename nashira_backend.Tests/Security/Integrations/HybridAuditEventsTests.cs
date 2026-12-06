using nashira_backend.Services.Audit;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: the audit event names are the plan's (§5.3), unique, and well-formed.
public class HybridAuditEventsTests
{
    private static readonly string[] Plan =
    [
        "integration.created", "integration.visibility_changed", "integration.disabled", "integration.deleted",
        "credential.bound", "credential.rotated", "credential.revoked",
        "egress.rule_added", "egress.private_approved", "egress.denied",
        "mcpjson.parsed", "openapi.imported",
        "grant.set", "grant.cleared", "tier.overridden",
        "manifest.update_detected", "manifest.deferred", "manifest.applied",
        "tool.quarantined", "tool.acknowledged", "screen.verdict",
        "approval.requested", "approval.approved", "approval.denied", "approval.expired",
        "approval.consumed", "approval.mismatch", "tool.call",
    ];

    [Fact]
    public void Every_plan_event_is_defined_once_and_nothing_else_is()
    {
        Assert.Equal(Plan.Order(), HybridAuditEvents.All.Order());
        Assert.Equal(HybridAuditEvents.All.Count, HybridAuditEvents.All.Distinct().Count());
    }

    [Fact]
    public void Names_are_lower_snake_entity_dot_action()
        => Assert.All(HybridAuditEvents.All, n => Assert.Matches("^[a-z]+\\.[a-z_]+$", n));
}
