using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>Where a call comes from. Recorded in the audit row.</summary>
public static class ToolCallSurface
{
    public const string Chat = "chat";
    public const string Workflow = "workflow";
    public const string Manual = "manual";
}

/// <summary>
/// One call that reaches a hub connection: the connection, the connector's own tool name (an MCP
/// tool, <c>operation:&lt;id&gt;</c> for a catalogued spec operation, <c>action:&lt;name&gt;</c> for an
/// integration action), the tool's own arguments (what is hashed), and the dispatcher-level tool and
/// arguments the role gate and the legacy deny rows look at.
/// </summary>
public sealed record HubToolCall(ConnectionRef Connection, string ToolName, JsonElement Args, string GateTool, JsonElement GateArgs);

/// <summary>The gate's answer for one call.</summary>
public sealed record GateResult(bool Allowed, string? RefusalCode, string? Tier, string? ToolSha256, string? ArgsSha256)
{
    public string Message => RefusalCode is null ? string.Empty : ToolCallRefusal.Message(RefusalCode);
    public bool NeedsApproval => Allowed && Tier is ToolRiskTier.Write or ToolRiskTier.Destructive;

    /// <summary>Every gate passed and the tier needs an exact-call approval, which this surface can ask for (chat).</summary>
    public bool ApprovalPossible { get; init; }

    /// <summary>The server's hints for this tool, as recorded with the manifest (shown next to Nashira's tier).</summary>
    public string? HintsJson { get; init; }
}

/// <summary>What became of a call that needs an exact-call approval.</summary>
public sealed record ApprovalOutcome(bool Authorized, Guid? ApprovalId, ApprovalTicket? Ticket, string? RefusalCode)
{
    public static ApprovalOutcome Consumed(Guid id) => new(true, id, null, null);
    public static ApprovalOutcome Requested(ApprovalTicket ticket) => new(false, null, ticket, ToolCallRefusal.ApprovalRequired);
    public static ApprovalOutcome Refused(string code) => new(false, null, null, code);
}

public interface IToolCallGate
{
    /// <summary>The hub call behind a chat tool call, or null when it does not reach a hub connection.</summary>
    Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct);

    /// <summary>The hub call for an MCP tool on a server, or null when the server is not a hub connection.</summary>
    Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct);

    /// <summary>The hub call for an integration action, or null when the integration is not a hub connection.</summary>
    Task<HubToolCall?> ResolveActionAsync(IntegrationEntity integration, IntegrationAction action, JsonElement arguments, CancellationToken ct);

    /// <summary>
    /// Runs every gate (PLAN 3.5) for the current user and audits the outcome (required write).
    /// Write and destructive calls are refused until exact-call approvals exist.
    /// </summary>
    Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct);

    /// <summary>
    /// For a call that passed every gate and needs an approval: consume one of the offered approvals
    /// that matches this exact call, or mint a new pending one for it. Nothing else authorizes it.
    /// </summary>
    Task<ApprovalOutcome> AuthorizeOrRequestAsync(
        HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered, Guid? conversationId, CancellationToken ct);
}

/// <summary>
/// The one policy enforcement point for calls on hub connections. Legacy connections never get
/// here (the resolvers return null), so they behave as before. Nothing here reads a secret, and
/// nothing it writes or logs carries an argument value: the audit row holds the arguments' hash.
/// </summary>
public sealed class ToolCallGate : IToolCallGate
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly PermissionClassifier _permissions;
    private readonly IToolResourceGuard _resources;
    private readonly IAuditLogger _audit;
    private readonly IApiSpecIndex _specs;
    private readonly ILogger<ToolCallGate> _logger;
    // Null where no approval can be issued (then a call that needs one is refused).
    private readonly CallApprovalService? _approvals;

    public ToolCallGate(
        AppDbContext db, ICurrentUser user, PermissionClassifier permissions, IToolResourceGuard resources,
        IAuditLogger audit, IApiSpecIndex specs, ILogger<ToolCallGate> logger, CallApprovalService? approvals = null)
    {
        _approvals = approvals;
        _db = db;
        _user = user;
        _permissions = permissions;
        _resources = resources;
        _audit = audit;
        _specs = specs;
        _logger = logger;
    }

    // ── resolution ─────────────────────────────────────────────────────────

    public async Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct)
    {
        switch (dispatcherTool)
        {
            case "mcp_call":
            {
                if (Str(args, "server") is not { Length: > 0 } serverName || Str(args, "tool") is not { Length: > 0 } tool) return null;
                var server = await _db.McpServers.AsNoTracking().FirstOrDefaultAsync(s => s.IsActive && s.Name == serverName, ct);
                if (server is null) return null;
                var arguments = args.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : EmptyObject;
                return await ResolveMcpAsync(server, tool.Trim(), arguments, ct) is { } call ? call with { GateArgs = args } : null;
            }
            case "execute_operation":
            {
                if (Str(args, "operation_id") is not { Length: > 0 } operationId) return null;
                await _specs.EnsureLoadedAsync(ct);
                var op = _specs.GetByOperationId(operationId);
                if (op is null) return null;
                var integrationId = await _db.AiApiSpecs.AsNoTracking()
                    .Where(s => s.Api == op.Api && s.IsActive)
                    .Select(s => s.IntegrationId)
                    .FirstOrDefaultAsync(ct);
                if (integrationId is not { } id) return null;
                var integration = await _db.Integrations.AsNoTracking().FirstOrDefaultAsync(i => i.IntegrationId == id && i.IsActive, ct);
                if (integration is null || integration.Origin != ConnectionOrigin.Hub) return null;
                var toolArgs = OperationArgs(args);
                return new HubToolCall(ToRef(integration), OperationTool(operationId), toolArgs, "execute_operation", args);
            }
            default:
                return null;
        }
    }

    public Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct)
    {
        if (server.Origin != ConnectionOrigin.Hub) return Task.FromResult<HubToolCall?>(null);
        var gateArgs = JsonSerializer.SerializeToElement(new { server = server.Name, tool, arguments });
        var connection = new ConnectionRef(ConnectionKind.Mcp, server.McpServerId, server.Name, server.OwnerUserId,
            server.Visibility, server.TrustState, server.Origin, server.Enabled);
        return Task.FromResult<HubToolCall?>(new HubToolCall(connection, tool, Object(arguments), "mcp_call", gateArgs));
    }

    public Task<HubToolCall?> ResolveActionAsync(IntegrationEntity integration, IntegrationAction action, JsonElement arguments, CancellationToken ct)
    {
        if (integration.Origin != ConnectionOrigin.Hub) return Task.FromResult<HubToolCall?>(null);
        var gateArgs = JsonSerializer.SerializeToElement(new { integration = integration.Slug, action = action.Name });
        return Task.FromResult<HubToolCall?>(new HubToolCall(ToRef(integration), ActionTool(action), Object(arguments), "execute_operation", gateArgs));
    }

    public static string OperationTool(string operationId) => "operation:" + operationId;
    public static string ActionTool(IntegrationAction action) => "action:" + action.Name;

    // ── evaluation ─────────────────────────────────────────────────────────

    public async Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct)
    {
        var c = call.Connection;
        string? argsSha = null;
        try
        {
            argsSha = CanonicalJson.Sha256Hex(call.Args);
        }
        catch (CanonicalJsonException)
        {
            // Arguments that have no canonical form cannot be bound to anything: refused outright.
            return await RefuseAsync(call, surface, ToolCallRefusal.ScreenRefused, null, null, null, ct);
        }

        var role = _user.IsAuthenticated ? (_user.Roles.FirstOrDefault() ?? "viewer") : null;
        var roleAllowed = role is not null && _permissions.IsAllowed(call.GateTool, role, _user);
        // Who may use the connection is read from the database, not from the caller's copy.
        var fresh = await ConnectionAccess.FindAsync(_db, c.Id, ct);
        var canUse = fresh is not null && fresh.IsHub && ConnectionAccess.CanUse(fresh, _user);
        var enabled = fresh?.Enabled ?? false;

        // An API connection's tools are pinned here, on use, but only once the role, access and enabled
        // gates have passed: nobody else's call writes anything or learns more than "not found". A tool
        // list that cannot be pinned (a duplicate name) counts as "not in the manifest", even when an
        // older active manifest exists, and the gates below refuse in their usual order.
        var pinnable = true;
        if (c.Kind == ConnectionKind.Api && roleAllowed && canUse && enabled)
            pinnable = await EnsureApiManifestAsync(c.Id, ct);

        var entry = !pinnable ? null : await _db.ToolManifests.AsNoTracking()
            .Where(m => m.ConnectionKind == c.Kind && m.ConnectionId == c.Id && m.Status == ToolManifestStatus.Active)
            .SelectMany(m => m.Entries)
            .FirstOrDefaultAsync(e => e.ToolName == call.ToolName, ct);
        var policy = entry is null ? null : await _db.ToolPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.ConnectionKind == c.Kind && p.ConnectionId == c.Id && p.ToolName == call.ToolName, ct);
        var toolEnabled = entry is not null && await ToolEnabledAsync(c, call.ToolName, ct);

        var userId = _user.IsAuthenticated ? _user.UserId : (Guid?)null;
        var grants = entry is null || userId is null ? [] : await _db.ToolGrants.AsNoTracking()
            .Where(g => g.ConnectionKind == c.Kind && g.ConnectionId == c.Id && g.ToolName == call.ToolName && g.RevokedAt == null
                        && (g.PrincipalUserId == userId || g.PrincipalUserId == null))
            .ToListAsync(ct);
        var sharedOk = fresh?.Visibility == ConnectionVisibility.Shared;
        var usable = grants.Where(g => g.PrincipalUserId == userId || (g.PrincipalUserId is null && sharedOk)).ToList();

        var resourceDenied = roleAllowed && await _resources.DenyReasonAsync(call.GateTool, call.GateArgs, ct) is not null;

        var decision = GrantEvaluation.Evaluate(new GateFacts(
            RoleAllowed: roleAllowed,
            CanUseConnection: canUse,
            ConnectionEnabled: enabled,
            InActiveManifest: entry is not null,
            ToolEnabled: toolEnabled,
            Quarantined: policy?.Quarantined ?? false,
            Tier: policy?.RiskTier,
            GrantExists: usable.Count > 0,
            GrantHashMatches: entry is not null && usable.Any(g => g.GrantedToolSha256 == entry.ToolSha256),
            ResourceDenied: resourceDenied));

        if (!decision.Allowed)
            return await RefuseAsync(call, surface, decision.RefusalCode!, policy?.RiskTier, entry?.ToolSha256, argsSha, ct);

        // Chat can ask for an exact-call approval; the caller does that next (AuthorizeOrRequestAsync).
        if (decision.NeedsApproval && surface == ToolCallSurface.Chat)
            return new GateResult(false, ToolCallRefusal.ApprovalRequired, decision.Tier, entry!.ToolSha256, argsSha)
            {
                ApprovalPossible = true,
                HintsJson = entry.HintsJson,
            };

        if (decision.NeedsApproval)
            return await RefuseAsync(call, surface,
                surface == ToolCallSurface.Manual ? ToolCallRefusal.ManualWriteRefused : ToolCallRefusal.ApprovalRequired,
                decision.Tier, entry!.ToolSha256, argsSha, ct);

        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, c.Id, HybridAuditEvents.Tool.Call,
                AuditBody(call, surface, "allowed", null, decision.Tier, entry!.ToolSha256, argsSha, null), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No record, no call.
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
            return new GateResult(false, ToolCallRefusal.AuditFailed, decision.Tier, entry!.ToolSha256, argsSha);
        }
        return new GateResult(true, null, decision.Tier, entry.ToolSha256, argsSha);
    }

    private async Task<GateResult> RefuseAsync(
        HubToolCall call, string surface, string code, string? tier, string? toolSha, string? argsSha, CancellationToken ct)
    {
        _logger.LogInformation("tool.gate.refused surface={Surface} connection={Connection} tool={Tool} code={Code}",
            surface, call.Connection.Id, call.ToolName, code);
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, call.Connection.Id, HybridAuditEvents.Tool.Call,
                AuditBody(call, surface, "refused", code, tier, toolSha, argsSha, null), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused either way; the missing row is in the log at warning level.
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", call.Connection.Id, call.ToolName);
        }
        return new GateResult(false, code, tier, toolSha, argsSha);
    }

    private static object AuditBody(HubToolCall call, string surface, string outcome, string? code, string? tier, string? toolSha,
        string? argsSha, Guid? approvalId) => new
    {
        approval_id = approvalId,
        surface,
        connection_kind = call.Connection.Kind,
        connection_id = call.Connection.Id,
        tool = call.ToolName,
        tier,
        outcome,
        code,
        tool_sha256 = toolSha,
        args_sha256 = argsSha,
    };

    public async Task<ApprovalOutcome> AuthorizeOrRequestAsync(
        HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered, Guid? conversationId, CancellationToken ct)
    {
        if (!evaluated.ApprovalPossible || _approvals is null || !_user.IsAuthenticated
            || evaluated.Tier is null || evaluated.ToolSha256 is null || evaluated.ArgsSha256 is null)
        {
            // No approval can be issued here: refused, and audited as such.
            var refused = await RefuseAsync(call, ToolCallSurface.Chat, ToolCallRefusal.ApprovalRequired,
                evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, ct);
            return ApprovalOutcome.Refused(refused.RefusalCode!);
        }

        var c = call.Connection;
        var binding = new ApprovalBinding(_user.UserId, conversationId, null, null, c.Kind, c.Id,
            await CredentialBindingAsync(c, ct), call.ToolName, evaluated.ToolSha256, evaluated.ArgsSha256, evaluated.Tier);

        // Only approvals of this user for this tool on this connection are tried, so an id offered for
        // another call in the same turn is not reported as a mismatch here.
        var ids = offered.ToList();
        var candidates = ids.Count == 0 ? [] : await _db.CallApprovals.AsNoTracking()
            .Where(a => ids.Contains(a.ApprovalId) && a.RequesterUserId == _user.UserId
                        && a.ConnectionKind == c.Kind && a.ConnectionId == c.Id && a.ToolName == call.ToolName)
            .Select(a => a.ApprovalId)
            .ToListAsync(ct);
        foreach (var id in candidates)
        {
            bool consumed;
            try
            {
                consumed = await _approvals.ConsumeAsync(id, binding, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
                return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
            }
            if (!consumed) continue;
            try
            {
                await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, c.Id, HybridAuditEvents.Tool.Call,
                    AuditBody(call, ToolCallSurface.Chat, "allowed", null, evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, id), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The approval is spent; the call does not run without its record.
                _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
                return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
            }
            return ApprovalOutcome.Consumed(id);
        }

        try
        {
            var ticket = await _approvals.MintAsync(binding, c.Name, HintTier(evaluated.HintsJson), ArgsPreview.For(call.Args), ApprovalTtl.Chat, ct);
            return ApprovalOutcome.Requested(ticket);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
            return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
        }
    }

    // What the server claims about the tool, for the card's "tier vs hint" line. Never used to decide.
    private static string? HintTier(string? hintsJson)
    {
        if (string.IsNullOrEmpty(hintsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(hintsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("destructiveHint", out var d) && d.ValueKind == JsonValueKind.True) return ToolRiskTier.Destructive;
            if (root.TryGetProperty("readOnlyHint", out var r) && r.ValueKind == JsonValueKind.True) return ToolRiskTier.Read;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>
    /// A stable reference to the credential the connection uses (never the credential itself): the
    /// linked credential's id, or a hash of the stored (encrypted) auth material. Rotating it voids
    /// any approval given under the old one.
    /// </summary>
    private async Task<string> CredentialBindingAsync(ConnectionRef c, CancellationToken ct)
    {
        if (c.Kind == ConnectionKind.Mcp)
        {
            var s = await _db.McpServers.AsNoTracking().Where(x => x.McpServerId == c.Id)
                .Select(x => new { x.AuthCredentialId, x.AuthConfigEncrypted }).FirstOrDefaultAsync(ct);
            return Binding(s?.AuthCredentialId, s?.AuthConfigEncrypted);
        }
        var i = await _db.Integrations.AsNoTracking().Where(x => x.IntegrationId == c.Id)
            .Select(x => new { x.AuthCredentialId, x.AuthConfig }).FirstOrDefaultAsync(ct);
        return Binding(i?.AuthCredentialId, i?.AuthConfig is null ? null : System.Text.Encoding.UTF8.GetBytes(i.AuthConfig));
    }

    private static string Binding(Guid? credentialId, byte[]? material) =>
        credentialId is { } id ? $"credential:{id:N}"
        : material is { Length: > 0 } m ? "material:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(m))
        : "none";

    private async Task<bool> ToolEnabledAsync(ConnectionRef c, string tool, CancellationToken ct)
    {
        if (c.Kind == ConnectionKind.Mcp)
            return await _db.McpTools.AsNoTracking().AnyAsync(
                t => t.McpServerId == c.Id && t.Name == tool && t.IsActive && t.Enabled && t.DisappearedAt == null, ct);
        if (tool.StartsWith("action:", StringComparison.Ordinal))
        {
            var name = tool["action:".Length..];
            return await _db.IntegrationActions.AsNoTracking().AnyAsync(
                a => a.IntegrationId == c.Id && a.Name == name && a.IsActive && a.Enabled, ct);
        }
        return true;
    }

    /// <summary>
    /// An API connection's tools are known locally (its catalogued actions and the spec operations
    /// linked to it), so its manifest is brought up to date here rather than at a sync.
    /// </summary>
    private async Task<bool> EnsureApiManifestAsync(Guid integrationId, CancellationToken ct)
    {
        var inputs = new List<ToolManifestInput>();
        var actions = await _db.IntegrationActions.AsNoTracking()
            .Where(a => a.IntegrationId == integrationId && a.IsActive)
            .ToListAsync(ct);
        foreach (var a in actions)
            inputs.Add(new ToolManifestInput(ActionTool(a), a.Description, Target(a.Method, a.Path), null,
                TierHeuristic.ForApiOperation(a.Method, a.OperationId ?? a.Name)));

        var apis = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IntegrationId == integrationId && s.IsActive)
            .Select(s => s.Api)
            .ToListAsync(ct);
        if (apis.Count > 0)
        {
            await _specs.EnsureLoadedAsync(ct);
            foreach (var op in _specs.All().Where(o => apis.Contains(o.Api)))
                inputs.Add(new ToolManifestInput(OperationTool(op.OperationId),
                    string.IsNullOrEmpty(op.Summary) ? op.Description : op.Summary, Target(op.Method, op.Path), null,
                    TierHeuristic.ForApiOperation(op.Method, op.OperationId)));
        }

        try
        {
            await ToolManifests.StageAsync(_db, ConnectionKind.Api, integrationId, inputs, DateTime.UtcNow, ct);
        }
        catch (DuplicateToolNamesException)
        {
            // Two catalogued actions (or operations) with one name: nothing can be pinned, so nothing runs.
            _logger.LogWarning("tool.gate.duplicate_tool_names connection={Connection}", integrationId);
            return false;
        }
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private static string Target(string method, string path) =>
        JsonSerializer.Serialize(new { method = method.ToUpperInvariant(), path });

    private static JsonElement OperationArgs(JsonElement args)
    {
        var parts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in new[] { "path_params", "query_params", "body" })
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v)) parts[key] = v;
        return JsonSerializer.SerializeToElement(parts);
    }

    private static JsonElement Object(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e : EmptyObject;

    private static ConnectionRef ToRef(IntegrationEntity i) =>
        new(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled);

    private static string? Str(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
