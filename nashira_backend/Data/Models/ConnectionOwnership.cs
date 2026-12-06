namespace nashira_backend.Data.Models;

// Hybrid integrations P0: ownership metadata on mcp_servers, integrations and ai_api_specs.
// Nothing reads these for enforcement yet; P2 ("Only me") does. They exist now so the
// backfill runs once, on a quiet release, instead of together with the enforcement change.

/// <summary>Who may see and use a connection. Values of <c>Visibility</c> on the connection rows.</summary>
public static class ConnectionVisibility
{
    /// <summary>Only the owner. The default for new rows when Integrations:Hub is on.</summary>
    public const string OwnerOnly = "owner_only";

    /// <summary>Everyone the role gate already lets in: today's behaviour, and the backfill for existing rows.</summary>
    public const string Shared = "shared";

    public static readonly IReadOnlyList<string> All = [OwnerOnly, Shared];
}

/// <summary>What Nashira itself knows about a connection's trustworthiness. Values of <c>TrustState</c>.</summary>
public static class ConnectionTrustState
{
    /// <summary>Added by a user and never reviewed. The default and the backfill.</summary>
    public const string Custom = "custom";

    /// <summary>An admin reviewed the current tool manifest (P5 records which one).</summary>
    public const string AdminReviewed = "admin_reviewed";

    /// <summary>An admin pinned the endpoint and the manifest hash.</summary>
    public const string VerifiedPinned = "verified_pinned";

    public static readonly IReadOnlyList<string> All = [Custom, AdminReviewed, VerifiedPinned];
}

/// <summary>The ownership columns shared by McpServer, Integration and AiApiSpec.</summary>
public interface IOwnedConnection
{
    Guid? CreatedBy { get; }
    Guid? OwnerUserId { get; set; }
    string Visibility { get; set; }
    bool VisibilityIsExplicit { get; }
}
