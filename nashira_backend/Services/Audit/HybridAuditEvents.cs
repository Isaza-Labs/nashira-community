namespace nashira_backend.Services.Audit;

// Audit event names for the Hybrid integrations work (PLAN §5.3). P0 defines the names only;
// no code writes them yet. Each group is an IAuditLogger entity type, and each constant is an
// action within it, so a call reads LogRequiredAsync(Integration.EntityType, id, Integration.Created).
// FullName joins the two the way the plan writes them ("integration.created").
//
// Payload rule for every one of these, recorded here so the writers in later phases inherit it:
// no secret values, no raw pasted mcp.json or spec text, no tool-call argument values except
// through ToolTelemetry.Redact; hashes (sha256) instead of content.
public static class HybridAuditEvents
{
    public static string FullName(string entityType, string action) => $"{entityType}.{action}";

    public static class Integration
    {
        public const string EntityType = "integration";
        public const string Created = "created";
        public const string VisibilityChanged = "visibility_changed";
        public const string Disabled = "disabled";
        public const string Deleted = "deleted";
    }

    public static class Credential
    {
        public const string EntityType = "credential";
        public const string Bound = "bound";
        public const string Rotated = "rotated";
        public const string Revoked = "revoked";
    }

    public static class Egress
    {
        public const string EntityType = "egress";
        public const string RuleAdded = "rule_added";
        public const string PrivateApproved = "private_approved";
        public const string Denied = "denied";
    }

    public static class McpJson
    {
        public const string EntityType = "mcpjson";
        public const string Parsed = "parsed";
    }

    public static class OpenApi
    {
        public const string EntityType = "openapi";
        public const string Imported = "imported";
    }

    public static class Grant
    {
        public const string EntityType = "grant";
        public const string Set = "set";
        public const string Cleared = "cleared";
    }

    public static class Tier
    {
        public const string EntityType = "tier";
        public const string Overridden = "overridden";
    }

    public static class Manifest
    {
        public const string EntityType = "manifest";
        public const string UpdateDetected = "update_detected";
        public const string Deferred = "deferred";
        public const string Applied = "applied";
    }

    public static class Tool
    {
        public const string EntityType = "tool";
        public const string Quarantined = "quarantined";
        public const string Acknowledged = "acknowledged";
        public const string Call = "call";
    }

    public static class Screen
    {
        public const string EntityType = "screen";
        public const string Verdict = "verdict";
    }

    public static class Approval
    {
        public const string EntityType = "approval";
        public const string Requested = "requested";
        public const string Approved = "approved";
        public const string Denied = "denied";
        public const string Expired = "expired";
        public const string Consumed = "consumed";
        public const string Mismatch = "mismatch";
    }

    /// <summary>Every event as "entity.action", in plan order.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        FullName(Integration.EntityType, Integration.Created),
        FullName(Integration.EntityType, Integration.VisibilityChanged),
        FullName(Integration.EntityType, Integration.Disabled),
        FullName(Integration.EntityType, Integration.Deleted),
        FullName(Credential.EntityType, Credential.Bound),
        FullName(Credential.EntityType, Credential.Rotated),
        FullName(Credential.EntityType, Credential.Revoked),
        FullName(Egress.EntityType, Egress.RuleAdded),
        FullName(Egress.EntityType, Egress.PrivateApproved),
        FullName(Egress.EntityType, Egress.Denied),
        FullName(McpJson.EntityType, McpJson.Parsed),
        FullName(OpenApi.EntityType, OpenApi.Imported),
        FullName(Grant.EntityType, Grant.Set),
        FullName(Grant.EntityType, Grant.Cleared),
        FullName(Tier.EntityType, Tier.Overridden),
        FullName(Manifest.EntityType, Manifest.UpdateDetected),
        FullName(Manifest.EntityType, Manifest.Deferred),
        FullName(Manifest.EntityType, Manifest.Applied),
        FullName(Tool.EntityType, Tool.Quarantined),
        FullName(Tool.EntityType, Tool.Acknowledged),
        FullName(Screen.EntityType, Screen.Verdict),
        FullName(Approval.EntityType, Approval.Requested),
        FullName(Approval.EntityType, Approval.Approved),
        FullName(Approval.EntityType, Approval.Denied),
        FullName(Approval.EntityType, Approval.Expired),
        FullName(Approval.EntityType, Approval.Consumed),
        FullName(Approval.EntityType, Approval.Mismatch),
        FullName(Tool.EntityType, Tool.Call),
    ];
}
