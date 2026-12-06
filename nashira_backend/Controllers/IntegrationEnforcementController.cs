using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using nashira_backend.Configuration;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Security;

namespace nashira_backend.Controllers;

// Per-tool grants and tier overrides on hub connections (Hybrid P1). Every route answers 404 while
// Integrations:Hub is off, before the body is read (RequireIntegrationsHub). The service checks the
// connection and the caller before it reads or writes anything else, and audits every change in the
// same save (required audit). Request bodies are strict: an unknown field is a 400, and every field
// whose absence could be read as something else must be present.
[ApiController]
[Route("api/integrations/{id:guid}")]
[Authorize(Policy = "Viewer")]
[RequireIntegrationsHub]
public class IntegrationEnforcementController : ControllerBase
{
    private readonly ToolGrantService _grants;
    private readonly IntegrationsOptions _options;

    public IntegrationEnforcementController(ToolGrantService grants, IntegrationsOptions options)
    {
        _grants = grants;
        _options = options;
    }

    // The resource filter answers first; this keeps a direct call (or a missing filter) closed too.
    private void RequireHub()
    {
        if (!_options.Hub) throw new NotFoundException("not found");
    }

    [HttpGet("tools")]
    [EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
    public async Task<ActionResult<ConnectionToolsView>> Tools(Guid id, CancellationToken ct)
    {
        RequireHub();
        return await _grants.ListAsync(id, ct);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class GrantRequest
    {
        [JsonPropertyName("tool")] public string Tool { get; set; } = string.Empty;

        // Required. A user id grants that user; an explicit null grants everyone the connection is
        // shared with (admin only). Absent is an error, never "everyone".
        [JsonPropertyName("principal_user_id")] public JsonElement PrincipalUserId { get; set; }

        // Required: true grants, false revokes. Absent is an error, never "grant".
        [JsonPropertyName("granted")] public bool? Granted { get; set; }
    }

    [SkipAudit] // audited by the service, in the same save as the change
    [HttpPost("grants")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Operator")]
    [BoundedRequestBody(RequestBodyLimits.HubCommand)]
    public async Task<ActionResult<GrantView?>> Grant(Guid id, [FromBody] GrantRequest req, CancellationToken ct)
    {
        RequireHub();
        if (string.IsNullOrWhiteSpace(req.Tool)) throw new ValidationException("tool is required");
        if (req.Granted is not { } granted) throw new ValidationException("granted is required (true or false)");
        Guid? principal = req.PrincipalUserId.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String when req.PrincipalUserId.TryGetGuid(out var g) && g != Guid.Empty => g,
            JsonValueKind.Undefined => throw new ValidationException(
                "principal_user_id is required: a user id, or null for everyone the connection is shared with"),
            _ => throw new ValidationException("principal_user_id must be a user id (GUID) or null"),
        };
        return await _grants.SetGrantAsync(id, req.Tool, principal, granted, ct);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class TierRequest
    {
        [JsonPropertyName("tool")] public string Tool { get; set; } = string.Empty;
        [JsonPropertyName("tier")] public string Tier { get; set; } = string.Empty;
    }

    [SkipAudit] // audited by the service, in the same save as the change
    [HttpPost("tiers")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Operator")]
    [BoundedRequestBody(RequestBodyLimits.HubCommand)]
    public async Task<ActionResult<ToolView>> Tier(Guid id, [FromBody] TierRequest req, CancellationToken ct)
    {
        RequireHub();
        if (string.IsNullOrWhiteSpace(req.Tool)) throw new ValidationException("tool is required");
        return await _grants.SetTierAsync(id, req.Tool, req.Tier, ct);
    }
}
