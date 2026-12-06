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
// Integrations:Hub is off. The service checks the connection and the caller before it reads or
// writes anything else, and audits every change in the same save (required audit).
[ApiController]
[Route("api/integrations/{id:guid}")]
[Authorize(Policy = "Viewer")]
public class IntegrationEnforcementController : ControllerBase
{
    private readonly ToolGrantService _grants;
    private readonly IntegrationsOptions _options;

    public IntegrationEnforcementController(ToolGrantService grants, IntegrationsOptions options)
    {
        _grants = grants;
        _options = options;
    }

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

    public sealed class GrantRequest
    {
        [JsonPropertyName("tool")] public string Tool { get; set; } = string.Empty;
        [JsonPropertyName("principal_user_id")] public Guid? PrincipalUserId { get; set; }
        [JsonPropertyName("granted")] public bool Granted { get; set; } = true;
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
        return await _grants.SetGrantAsync(id, req.Tool, req.PrincipalUserId, req.Granted, ct);
    }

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
