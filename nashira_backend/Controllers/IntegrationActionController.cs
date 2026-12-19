using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Exceptions;
using nashira_backend.Services.Common;
using nashira_backend.Services.Identity;
using ActionEntity = nashira_backend.Data.Models.IntegrationAction;
using Microsoft.AspNetCore.RateLimiting;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using System.Diagnostics;
using System.Text.Json;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Ai.Enforcement;

namespace nashira_backend.Controllers;

// The catalog of operations an integration exposes. Rows are normally produced by
// POST /api/integrations/{id}/sync-actions from the linked OpenAPI specs, so there
// is no create endpoint here — an action without a spec behind it would be a
// definition nothing can keep in step. What an admin can do is curate: rename,
// recategorise, correct read_only, and disable — and try an action once from the
// test bench before a workflow depends on it.
[ApiController]
[Route("api/integrations/{integrationId:guid}/actions")]
[Authorize(Policy = "Viewer")]
[EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
public class IntegrationActionController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IAuditLogger _audit;
    private readonly ILogger _logger;

    public IntegrationActionController(AppDbContext db, ICurrentUser user, IAuditLogger audit,
        ILogger<IntegrationActionController>? logger = null)
    {
        _db = db;
        _user = user;
        _audit = audit;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationActionController>.Instance;
    }

    [HttpGet]
    public async Task<ActionResult<ListResponse<IntegrationActionResponse>>> Get(
        Guid integrationId, string? category = null, string? q = null, bool includeRetired = false,
        int limit = 100, int offset = 0, CancellationToken ct = default)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);
        await EnsureIntegrationAsync(integrationId, ct);

        var query = _db.IntegrationActions.AsNoTracking().Where(a => a.IntegrationId == integrationId);
        // Retired = the spec stopped describing it. Hidden by default so the catalog
        // reflects what can actually be called today.
        if (!includeRetired) query = query.Where(a => a.IsActive);
        if (!string.IsNullOrWhiteSpace(category)) query = query.Where(a => a.Category == category);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = $"%{q}%";
            query = query.Where(a =>
                EF.Functions.ILike(a.Name, pattern)
                || EF.Functions.ILike(a.Path, pattern)
                || (a.OperationId != null && EF.Functions.ILike(a.OperationId, pattern)));
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(a => a.Category).ThenBy(a => a.Path).ThenBy(a => a.Method)
            .Skip(offset).Take(limit).ToListAsync(ct);

        return new OkObjectResult(new ListResponse<IntegrationActionResponse>
        {
            Items = rows.Select(ToResponse).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<IntegrationActionDetailResponse>> GetById(
        Guid integrationId, Guid id, CancellationToken ct)
    {
        await EnsureIntegrationAsync(integrationId, ct);
        var row = await Find(integrationId, id, ct);
        return new IntegrationActionDetailResponse
        {
            IntegrationActionId = row.IntegrationActionId,
            IntegrationId = row.IntegrationId,
            OperationId = row.OperationId,
            Name = row.Name,
            Description = row.Description,
            Method = row.Method,
            Path = row.Path,
            Category = row.Category,
            ReadOnly = row.ReadOnly,
            Enabled = row.Enabled,
            IsActive = row.IsActive,
            UpdatedAt = row.UpdatedAt,
            PathParams = row.PathParamsJson,
            QueryParams = row.QueryParamsJson,
            RequestBody = row.RequestBodyJson,
        };
    }

    [HttpPut("{id:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<IntegrationActionResponse>> Update(
        Guid integrationId, Guid id, [FromBody] UpdateIntegrationAction dto, CancellationToken ct)
    {
        var row = await Find(integrationId, id, ct);

        // Method and path are the spec's to own — a re-sync would overwrite an edit
        // here, so they are not editable rather than silently reverted later.
        if (dto.Name is not null && dto.Name.Trim().Length > 0) row.Name = dto.Name.Trim();
        if (dto.Description is not null) row.Description = dto.Description;
        if (dto.Category is not null) row.Category = dto.Category.Trim();
        if (dto.ReadOnly is not null) row.ReadOnly = dto.ReadOnly.Value;
        if (dto.Enabled is not null) row.Enabled = dto.Enabled.Value;
        row.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return ToResponse(row);
    }

    // The test bench: fires one action exactly as a workflow step would and returns
    // what came back. It goes through IntegrationActionSnippetHandler itself rather
    // than a copy of it, so URL building, the SSRF guard, the integration's auth, TLS
    // policy and the "disabled" refusals are the ones a run will meet — a bench with
    // its own HTTP code would be a second implementation that passes where a workflow
    // fails. Nothing is persisted: no run, no step. The call itself is real, so a POST
    // or DELETE here changes the upstream system; the UI says so before it fires.
    //
    // It runs exactly the integration and action in the route, by id (the handler's
    // ExecuteExactAsync), not by slug and name: another action whose name equals this
    // one's operation id, or another visible integration with the same slug, is never
    // the one that runs, and the audit row names the action that did. And it is called
    // through the workflow's own wrapper (SnippetCall): output is withheld once a secret
    // was resolved, and a denial comes back as a failed result with its code, audited
    // like any other test. A handler bug comes back as a failed test with fixed text and
    // its code; the exception itself (which can name a database host, a query or a URL)
    // goes to the log only.
    [SkipAudit] // self-audits: the generic row would store the upstream's response body
    [HttpPost("{id:guid}/test")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<TestIntegrationActionResponse>> Test(
        Guid integrationId, Guid id, [FromBody] TestIntegrationActionRequest? dto, CancellationToken ct)
    {
        var action = await Find(integrationId, id, ct);
        if (!action.IsActive)
            throw new ValidationException("this action is retired — its spec no longer describes it");

        // Reloaded under the caller's visibility too, not only checked by Find above: one hidden from the
        // caller in between answers as missing, the same as at Find.
        var integration = await _db.Integrations.AsNoTracking()
            .Where(i => i.IntegrationId == integrationId && i.IsActive).VisibleTo(_user)
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("integration not found");

        // Registered only where the workflow engine runs (SnippetHandlerCatalog); a
        // deployment without it has nothing to test with, and should say that rather
        // than 500 on a missing service.
        var handler = HttpContext.RequestServices.GetService<IntegrationActionSnippetHandler>()
            ?? throw new ConflictException(
                "action tests run through the workflow engine, which this deployment does not enable");

        dto ??= new TestIntegrationActionRequest();
        var input = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            // What the step's messages name. The integration and the action that run are the ids passed below.
            ["integration"] = integration.Slug,
            ["action"] = action.Name,
            ["params"] = ObjectOrNull(dto.Params, "params"),
            ["query"] = ObjectOrNull(dto.Query, "query"),
            ["body"] = dto.Body is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } b ? b : null,
        });
        var request = new SnippetRequest
        {
            NodeId = "action-test",
            WorkflowId = Guid.Empty,
            SnippetId = null,
            SnippetType = Data.Models.Snippet.TypeIntegrationAction,
            Input = input,
            TimeoutSeconds = 30,
            TriggeredBy = _user.UserId,
        };

        var watch = Stopwatch.StartNew();
        var result = await SnippetCall.RunAsync(request,
            (r, c) => handler.ExecuteExactAsync(r, integration.IntegrationId, action.IntegrationActionId, c),
            redactOutput: false, exposeExceptionMessage: false, _logger, ct);
        watch.Stop();
        // The caller stopped waiting: cancellation, not a failed test, also when the handler returned a result
        // rather than throwing as it stopped.
        ct.ThrowIfCancellationRequested();

        // A test is a real call — a DELETE here deleted something — so it is on the
        // record. What was called and how it went; not the response body, which is the
        // upstream's data and has no business in a hash-chained audit table. A withheld
        // result has no status code to read, and none is recorded.
        int? statusCode = result.Output.ValueKind == JsonValueKind.Object
            && result.Output.TryGetProperty("status_code", out var sc) && sc.TryGetInt32(out var code)
                ? code : null;
        await _audit.LogAsync("integration_action", action.IntegrationActionId, "test",
            before: null,
            after: new
            {
                integration = integration.Name,
                action = action.Name,
                method = action.Method,
                path = action.Path,
                success = result.Success,
                status_code = statusCode,
                error_code = result.ErrorCode,
            },
            ct: ct);

        return new TestIntegrationActionResponse
        {
            Success = result.Success,
            Error = string.IsNullOrEmpty(result.Error) ? null : result.Error,
            ErrorCode = result.ErrorCode,
            ElapsedMs = watch.ElapsedMilliseconds,
            Output = result.Output.ValueKind == JsonValueKind.Undefined ? null : result.Output,
        };
    }

    private static JsonElement? ObjectOrNull(JsonElement? value, string field)
    {
        if (value is null || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.Value.ValueKind != JsonValueKind.Object)
            throw new ValidationException($"`{field}` must be a JSON object");
        return value.Value;
    }

    private async Task EnsureIntegrationAsync(Guid integrationId, CancellationToken ct)
    {
        // Someone else's owner-only hub integration answers exactly as one that does not exist.
        if (!await _db.Integrations.Where(i => i.IntegrationId == integrationId && i.IsActive).VisibleTo(_user).AnyAsync(ct))
            throw new NotFoundException("integration not found");
    }

    private async Task<ActionEntity> Find(Guid integrationId, Guid id, CancellationToken ct)
    {
        // Every route: the integration must be one the caller may see.
        await EnsureIntegrationAsync(integrationId, ct);
        var row = await _db.IntegrationActions.FirstOrDefaultAsync(
            a => a.IntegrationActionId == id && a.IntegrationId == integrationId, ct);
        if (row is null) throw new NotFoundException("integration action not found");
        return row;
    }

    private static IntegrationActionResponse ToResponse(ActionEntity a) => new()
    {
        IntegrationActionId = a.IntegrationActionId,
        IntegrationId = a.IntegrationId,
        OperationId = a.OperationId,
        Name = a.Name,
        Description = a.Description,
        Method = a.Method,
        Path = a.Path,
        Category = a.Category,
        ReadOnly = a.ReadOnly,
        Enabled = a.Enabled,
        IsActive = a.IsActive,
        UpdatedAt = a.UpdatedAt,
    };
}
