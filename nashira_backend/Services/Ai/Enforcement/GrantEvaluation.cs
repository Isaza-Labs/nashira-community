using nashira_backend.Data.Models;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>The fixed refusal codes of the per-tool enforcement. The text that goes with each is fixed too.</summary>
public static class ToolCallRefusal
{
    public const string RoleDenied = "role_denied";
    public const string NotFound = "connection_not_found";
    public const string Disabled = "connection_disabled";
    public const string ManifestMismatch = "manifest_mismatch";
    public const string ToolDisabled = "tool_disabled";
    public const string ToolBlocked = "tool_blocked";
    public const string ToolQuarantined = "tool_quarantined";
    public const string NotGranted = "tool_not_granted";
    public const string ResourceDenied = "resource_denied";
    public const string ScreenRefused = "screen_refused";
    public const string ApprovalRequired = "approval_required";
    public const string ApprovalRefused = "approval_refused";
    public const string ApprovalRequiresAdmin = "approval_requires_admin";
    public const string ManualWriteRefused = "hub_write_not_available_here";
    public const string AuditFailed = "audit_failed";
    public const string ApprovalPreviewTooLarge = "approval_preview_too_large";

    /// <summary>
    /// Every code the host decides for a hub call: the gate's refusals above, the egress and redirect refusals enforced
    /// on the wire, a failure whose exception graph could not be inspected in full (reported with fixed text, never
    /// retried), the refusal to call an OAuth MCP server whose authorization is not available (nothing is sent), and an
    /// ambiguous connection reference (two connections the caller may see match; nothing is run). Each names a fixed
    /// condition and carries nothing of the call's payload, so a workflow step whose output is withheld still reports it
    /// (<see cref="Worker.StepOutputPrivacy"/>). Exact and case-sensitive. A new host-decided code of these paths belongs
    /// here; a test holds every such constant to this set.
    /// </summary>
    public static readonly IReadOnlySet<string> HostCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        RoleDenied, NotFound, Disabled, ManifestMismatch, ToolDisabled, ToolBlocked, ToolQuarantined, NotGranted, ResourceDenied,
        ScreenRefused, ApprovalRequired, ApprovalRefused, ApprovalRequiresAdmin, ManualWriteRefused, AuditFailed, ApprovalPreviewTooLarge,
        nashira_backend.Services.Net.EgressRefusedException.Code, nashira_backend.Services.Net.RedirectRefusedException.Code,
        nashira_backend.Services.Net.RedirectSearch.IncompleteCode,
        nashira_backend.Services.Mcp.McpAuthUnavailableException.FailureCode,
        ConnectionVisibilityFilters.AmbiguousCode,
    };

    /// <summary>The text for each code. None of it names a host, a path, an argument or a secret.</summary>
    public static string Message(string code) => code switch
    {
        RoleDenied => "Your role may not call this tool.",
        NotFound => "No such connection.",
        Disabled => "This connection is disabled.",
        ManifestMismatch => "This tool is not in the connection's current tool list; sync the connection.",
        ToolDisabled => "An administrator disabled this tool.",
        ToolBlocked => "This tool is blocked.",
        ToolQuarantined => "This tool is quarantined and cannot be used until an administrator releases it.",
        NotGranted => "This tool is not enabled for you on this connection. Ask the connection's owner to enable it.",
        ResourceDenied => "You may not use this connection.",
        ScreenRefused => "The call's arguments were refused by screening; no approval can be issued for them.",
        ApprovalRequired => "This call needs your approval of this exact call before it runs.",
        ApprovalRefused => "No valid approval matches this exact call; it was not run.",
        ApprovalRequiresAdmin => "A destructive call on a shared connection can only be run by an administrator.",
        ManualWriteRefused => "Write and destructive tools of hub connections cannot be called from this endpoint.",
        AuditFailed => "The call could not be recorded, so it was not run.",
        ApprovalPreviewTooLarge => "The call's arguments are too large to show in full for approval, so it was not run.",
        _ => "The call was refused.",
    };
}

/// <summary>What the gates say before any approval: refuse, or the tier that decides what happens next.</summary>
public sealed record GrantDecision(bool Allowed, string? RefusalCode, string? Tier)
{
    public static GrantDecision Refuse(string code) => new(false, code, null);
    public static GrantDecision Allow(string tier) => new(true, null, tier);
    public bool NeedsApproval => Allowed && Tier is ToolRiskTier.Write or ToolRiskTier.Destructive;
    public bool NeedsTypedConfirmation => Allowed && Tier == ToolRiskTier.Destructive;
}

/// <summary>The facts the gates look at for one call on a hub connection.</summary>
public sealed record GateFacts(
    bool RoleAllowed,
    bool CanUseConnection,
    bool ConnectionEnabled,
    bool InActiveManifest,
    bool ToolEnabled,
    bool Quarantined,
    string? Tier,
    bool GrantExists,
    bool GrantHashMatches,
    bool ResourceDenied);

/// <summary>
/// The AND of the per-call gates, in order; the first that fails decides the refusal.
/// A pure function, so its whole truth table is tested.
/// </summary>
public static class GrantEvaluation
{
    public static GrantDecision Evaluate(GateFacts f)
    {
        if (!f.RoleAllowed) return GrantDecision.Refuse(ToolCallRefusal.RoleDenied);
        if (!f.CanUseConnection) return GrantDecision.Refuse(ToolCallRefusal.NotFound);
        if (!f.ConnectionEnabled) return GrantDecision.Refuse(ToolCallRefusal.Disabled);
        if (!f.InActiveManifest || f.Tier is null) return GrantDecision.Refuse(ToolCallRefusal.ManifestMismatch);
        if (!f.ToolEnabled) return GrantDecision.Refuse(ToolCallRefusal.ToolDisabled);
        if (f.Quarantined) return GrantDecision.Refuse(ToolCallRefusal.ToolQuarantined);
        if (f.Tier == ToolRiskTier.Blocked) return GrantDecision.Refuse(ToolCallRefusal.ToolBlocked);
        if (!f.GrantExists || !f.GrantHashMatches) return GrantDecision.Refuse(ToolCallRefusal.NotGranted);
        if (f.ResourceDenied) return GrantDecision.Refuse(ToolCallRefusal.ResourceDenied);
        return f.Tier is ToolRiskTier.Read or ToolRiskTier.Write or ToolRiskTier.Destructive
            ? GrantDecision.Allow(f.Tier)
            : GrantDecision.Refuse(ToolCallRefusal.ToolBlocked); // an unknown tier is never allowed
    }
}
