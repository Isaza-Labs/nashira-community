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

// Exact-call approvals. The requester decides an approval the chat asked for; anyone
// else is told it does not exist. A destructive call on a shared connection needs a requester who is
// an administrator and the confirmation text typed exactly. 404 while Integrations:Hub is off, before
// the body is read. Every decision is audited by the service in the same save.
[ApiController]
[Route("api/approvals")]
[Authorize(Policy = "Viewer")]
[RequireIntegrationsHub]
public class ApprovalsController : ControllerBase
{
    private readonly CallApprovalService _approvals;
    private readonly IntegrationsOptions _options;

    public ApprovalsController(CallApprovalService approvals, IntegrationsOptions options)
    {
        _approvals = approvals;
        _options = options;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class DecideRequest
    {
        // "approve" or "deny"; anything else (or nothing) is refused.
        [JsonPropertyName("decision")] public string? Decision { get; set; }
        [JsonPropertyName("confirm_text")] public string? ConfirmText { get; set; }
    }

    public sealed record DecideResponse(
        [property: JsonPropertyName("approval_id")] Guid ApprovalId,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("expires_at")] DateTime ExpiresAt);

    [SkipAudit] // audited by the service, in the same save as the decision
    [HttpPost("{id:guid}/decide")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [BoundedRequestBody(RequestBodyLimits.HubCommand)]
    public async Task<ActionResult<DecideResponse>> Decide(Guid id, [FromBody] DecideRequest req, CancellationToken ct)
    {
        // The resource filter answers first; this keeps a direct call (or a missing filter) closed too.
        if (!_options.Hub) throw new NotFoundException("not found");
        var approve = req.Decision switch
        {
            "approve" => true,
            "deny" => false,
            _ => throw new ValidationException("decision must be \"approve\" or \"deny\""),
        };
        var row = await _approvals.DecideAsync(id, approve, req.ConfirmText, ct);
        return new DecideResponse(row.ApprovalId, row.Status, row.ExpiresAt);
    }
}
