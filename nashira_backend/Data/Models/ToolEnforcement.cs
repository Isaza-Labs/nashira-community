namespace nashira_backend.Data.Models;

// Hybrid integrations P1: the rows behind per-tool enforcement. A "connection" is an MCP server or
// an API integration; both live in their own tables, so a row names one by kind and id instead of a
// foreign key. These tables are append-only or keyed by (connection, tool), so none of them uses
// BaseModel's soft delete.

/// <summary>Where a connection came from. Values of <c>Origin</c> on mcp_servers and integrations.</summary>
public static class ConnectionOrigin
{
    /// <summary>Created before the hub, or outside it. Keeps today's behaviour (name approvals, no grants).</summary>
    public const string Legacy = "legacy";

    /// <summary>Created through the integrations hub: default-deny grants, tiers and exact-call approvals.</summary>
    public const string Hub = "hub";

    public static readonly IReadOnlyList<string> All = [Legacy, Hub];
}

/// <summary>The kind half of a connection reference.</summary>
public static class ConnectionKind
{
    public const string Mcp = "mcp";
    public const string Api = "api";

    public static readonly IReadOnlyList<string> All = [Mcp, Api];
}

/// <summary>Nashira's own risk tier for a tool, independent of what the server says about it.</summary>
public static class ToolRiskTier
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Destructive = "destructive";
    public const string Blocked = "blocked";

    public static readonly IReadOnlyList<string> All = [Read, Write, Destructive, Blocked];

    /// <summary>Order for "raise" and "lower": read &lt; write &lt; destructive &lt; blocked.</summary>
    public static int Rank(string tier) => tier switch
    {
        Read => 0,
        Write => 1,
        Destructive => 2,
        Blocked => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(tier), "unknown risk tier"),
    };
}

/// <summary>Where a tool's tier came from.</summary>
public static class ToolTierSource
{
    public const string Heuristic = "heuristic";
    public const string Admin = "admin";
    // Raised by the connection owner (an owner may raise a tier, never lower one).
    public const string Owner = "owner";
}

/// <summary>Values of <c>ToolManifest.Status</c>.</summary>
public static class ToolManifestStatus
{
    public const string Active = "active";
    public const string Pending = "pending";
    public const string Superseded = "superseded";
}

/// <summary>A pinned snapshot of a connection's tools. One active row per connection.</summary>
public class ToolManifest
{
    public Guid ToolManifestId { get; set; }
    public string ConnectionKind { get; set; } = Models.ConnectionKind.Mcp;
    public Guid ConnectionId { get; set; }
    public int VersionSeq { get; set; }
    // SHA-256 (hex) over the sorted tool hashes.
    public string ManifestSha256 { get; set; } = string.Empty;
    public string Status { get; set; } = ToolManifestStatus.Active;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<ToolManifestEntry> Entries { get; set; } = [];
}

/// <summary>One tool in a manifest, as the server described it.</summary>
public class ToolManifestEntry
{
    public Guid ToolManifestId { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string? Description { get; set; }
    // Stored as text, not jsonb: jsonb reorders keys, and the hash below is over this exact text.
    public string InputSchemaJson { get; set; } = "{}";
    public string? HintsJson { get; set; }
    // SHA-256 (hex) of the RFC 8785 canonical form of {name, description, input_schema}.
    public string ToolSha256 { get; set; } = string.Empty;
}

/// <summary>Nashira's review of one tool: its tier, and whether it is quarantined.</summary>
public class ToolPolicy
{
    public string ConnectionKind { get; set; } = Models.ConnectionKind.Mcp;
    public Guid ConnectionId { get; set; }
    public string ToolName { get; set; } = string.Empty;
    // The tier in force: the heuristic's, or an admin's override.
    public string RiskTier { get; set; } = ToolRiskTier.Write;
    // What the heuristic said last time it ran, kept when an admin overrides the tier.
    public string HeuristicTier { get; set; } = ToolRiskTier.Write;
    public string TierSource { get; set; } = ToolTierSource.Heuristic;
    // The heuristic tier in force when an admin last set the tier. A sync lifts the admin's override
    // only when the heuristic rises above this, not above whatever the last sync happened to store.
    public string? AdminBaselineTier { get; set; }
    public bool Quarantined { get; set; }
    public Guid? ReviewedBy { get; set; }
    public string? ReviewedManifestSha256 { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Permission for one principal (or, with a null principal, everyone the connection is shared with)
/// to call one tool, for as long as the tool's hash is the one granted. Revoked by stamping
/// <see cref="RevokedAt"/>; never deleted.
/// </summary>
public class ToolGrant
{
    public Guid ToolGrantId { get; set; }
    public string ConnectionKind { get; set; } = Models.ConnectionKind.Mcp;
    public Guid ConnectionId { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public Guid? PrincipalUserId { get; set; }
    public Guid GrantedBy { get; set; }
    public string GrantedToolSha256 { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Values of <c>CallApproval.Status</c>.</summary>
public static class CallApprovalStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
    public const string Expired = "expired";
}

/// <summary>
/// An approval of one exact call. Server-side only: the client holds the id, and every other field
/// is re-derived from the call being executed and must match. One-shot: consumed atomically.
/// </summary>
public class CallApproval
{
    public Guid ApprovalId { get; set; }
    public Guid RequesterUserId { get; set; }
    public Guid? ApproverUserId { get; set; }
    public Guid? ConversationId { get; set; }
    public Guid? RunId { get; set; }
    public int? StepSeq { get; set; }
    public string ConnectionKind { get; set; } = Models.ConnectionKind.Mcp;
    public Guid ConnectionId { get; set; }
    // A stable reference to the credential in use (not the credential): a rotation voids the approval.
    public string? CredentialBindingId { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string ToolSha256 { get; set; } = string.Empty;
    public string ArgsSha256 { get; set; } = string.Empty;
    public string Tier { get; set; } = ToolRiskTier.Write;
    public string? ConfirmTextSha256 { get; set; }
    public string RedactedArgsPreview { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public string Status { get; set; } = CallApprovalStatus.Pending;
    public DateTime? DecidedAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
}
