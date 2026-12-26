using nashira_backend.Services.Ai.Enforcement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Skill;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Common;
using nashira_backend.Services.Identity;
using SkillEntity = nashira_backend.Data.Models.AiPromptSkill;
using BuiltinSkillOverride = nashira_backend.Data.Models.BuiltinSkillOverride;
using ValidationRecordEntity = nashira_backend.Data.Models.ValidationRecord;
using nashira_backend.Services.Audit;
using Microsoft.AspNetCore.RateLimiting;
using nashira_backend.Services.Security;

namespace nashira_backend.Controllers;

// Admin CRUD for tenant-authored prompt skills. Every upload is security-validated
// and recorded; a successful write hot-reloads the agent prompt for the tenant.
[ApiController]
[Route("api/skills")]
[Authorize(Policy = "Admin")]
[EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
public class AiPromptSkillController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly ITemplateSecurityValidator _validator;
    private readonly IValidationRecorder _recorder;
    private readonly ISkillPromptLoader _loader;
    private readonly IAuditLogger _audit;

    public AiPromptSkillController(
        AppDbContext db, ICurrentUser user, ITemplateSecurityValidator validator,
        IValidationRecorder recorder, ISkillPromptLoader loader, IAuditLogger audit)
    {
        _db = db;
        _user = user;
        _validator = validator;
        _recorder = recorder;
        _loader = loader;
        _audit = audit;
    }

    [HttpGet]
    public async Task<ActionResult<ListResponse<AiPromptSkillResponse>>> Get(
        Guid? integrationId = null, bool globalOnly = false,
        int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);
        // Never a skill bound to someone else's owner-only hub integration.
        // Owned means owned by the caller as ConnectionAccess decides it: not when acting for others.
        var signedIn = _user.IsAuthenticated;
        var owns = ConnectionAccess.OwnerIdentity(_user) is not null;
        var callerId = ConnectionAccess.OwnerIdentity(_user) ?? Guid.Empty;
        var q = _db.AiPromptSkills.AsNoTracking().Where(s => s.IsActive)
            .Where(s => s.IntegrationId == null || !_db.Integrations.Any(i => i.IntegrationId == s.IntegrationId && i.Origin == Data.Models.ConnectionOrigin.Hub
                && !(signedIn && (i.Visibility == Data.Models.ConnectionVisibility.Shared || (owns && i.OwnerUserId == callerId)))));
        // Catalog pages split global (unscoped) skills from the ones bound to an
        // integration; both filters ride the IntegrationId index.
        if (globalOnly) q = q.Where(s => s.IntegrationId == null);
        else if (integrationId is { } iid) q = q.Where(s => s.IntegrationId == iid);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(s => s.Priority).ThenBy(s => s.Name).Skip(offset).Take(limit).ToListAsync(ct);
        return new OkObjectResult(new ListResponse<AiPromptSkillResponse>
        {
            Items = rows.Select(ToResponse).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        });
    }

    // Built-in file skills (Skills/*.md) that prefix every tenant prompt, in prompt
    // order, each with the content the prompt uses: an admin's stored edit when there is
    // one (overridden = true), the shipped file otherwise.
    [HttpGet("builtin")]
    public async Task<ActionResult<IEnumerable<BuiltinSkillResponse>>> Builtin(CancellationToken ct)
    {
        var builtins = await _loader.ListBuiltinsAsync(ct);
        return new OkObjectResult(builtins.Select(ToResponse).ToList());
    }

    // Edits a built-in skill. Same security validation as uploaded skills. The edit is
    // stored in the database and served in place of the shipped file, which is never
    // written: it survives a redeploy, every replica sees it, and the container can run
    // with a read-only root filesystem. DELETE below puts the shipped content back.
    [SkipAudit] // a required audit row, committed with the change (CommitBuiltinChangeAsync)
    [HttpPut("builtin/{**name}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<BuiltinSkillResponse>> UpdateBuiltin(
        string name, [FromBody] UpdateBuiltinSkill dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Content)) throw new ValidationException("content is required");
        await ValidateAndRecordAsync(name, dto.Content, ct);

        var change = await CommitBuiltinChangeAsync(name, dto.Content, "update", ct)
            ?? throw new NotFoundException($"built-in skill '{name}' not found");
        return new OkObjectResult(ToResponse(change.After));
    }

    // Resets a built-in skill to the content shipped with this backend by deleting its
    // stored edit. Idempotent: with no stored edit it changes nothing (and records
    // nothing) and still answers with the shipped content. 404 for a name the PUT would
    // refuse.
    [SkipAudit] // a required audit row, committed with the change (CommitBuiltinChangeAsync)
    [HttpDelete("builtin/{**name}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<BuiltinSkillResponse>> ResetBuiltin(string name, CancellationToken ct)
    {
        var change = await CommitBuiltinChangeAsync(name, null, "reset", ct)
            ?? throw new NotFoundException($"built-in skill '{name}' not found");
        return new OkObjectResult(ToResponse(change.After));
    }

    // The change and its required audit row commit together or not at all, and the row's
    // before and after are what the change read and wrote inside that transaction (the
    // loader serializes changes of one skill), so neither a concurrent edit nor a failure
    // after the commit can leave a change unaudited or recorded against the wrong content.
    // Built-in skills are text that goes into every system prompt, like the uploaded ones,
    // so the record carries the content on both sides. Its own entity type: a built-in has
    // no row id, and "ai_prompt_skill" delete events are restorable rows.
    private async Task<BuiltinSkillChange?> CommitBuiltinChangeAsync(
        string name, string? content, string action, CancellationToken ct)
    {
        BuiltinSkillChange? change = null;
        var editor = _user.IsAuthenticated ? _user.UserId : (Guid?)null;
        async Task<AuditChange?> Apply(CancellationToken token)
        {
            change = await _loader.ApplyBuiltinChangeAsync(_db, name, content, editor, token);
            return change is { Changed: true } c ? new AuditChange(Snapshot(c.Before), Snapshot(c.After)) : null;
        }

        try
        {
            if (_audit is ITransactionalAuditLogger atomic)
            {
                await atomic.LogRequiredWithChangeDiffAsync(Apply, BuiltinAuditEntity, null, action, ct);
            }
            else
            {
                // Any other logger (tests): a plain transaction around the change and its required row.
                await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
                if (await Apply(ct) is { } diff)
                {
                    await _audit.LogRequiredAsync(BuiltinAuditEntity, null, action,
                        new { before = diff.Before, after = diff.After }, ct);
                    await _db.SaveChangesAsync(ct);
                    if (tx is not null) await tx.CommitAsync(ct);
                }
            }
        }
        catch
        {
            // Nothing was committed: nothing of it stays staged in this request's context either.
            foreach (var entry in _db.ChangeTracker.Entries<BuiltinSkillOverride>().ToList())
                entry.State = EntityState.Detached;
            throw;
        }

        // Logged and the prompt cache dropped only now, after the commit.
        if (change is not null) _loader.BuiltinChangeCommitted(change);
        return change;
    }

    internal const string BuiltinAuditEntity = "builtin_skill";

    private static object Snapshot(BuiltinSkill b) => new
    {
        name = b.Name,
        overridden = b.Overridden,
        content = b.Content,
    };

    private static BuiltinSkillResponse ToResponse(BuiltinSkill b) => new()
    {
        Name = b.Name,
        Content = b.Content,
        Overridden = b.Overridden,
        UpdatedAt = b.UpdatedAt,
    };

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AiPromptSkillResponse>> GetById(Guid id, CancellationToken ct)
        => ToResponse(await Find(id, ct));

    [SkipAudit] // self-audits below, with a real before/after
    [HttpPost]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<AiPromptSkillResponse>> Post([FromBody] CreateAiPromptSkill dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Name)) throw new ValidationException("name is required");
        var name = dto.Name.Trim();
        await ValidateAndRecordAsync(name, dto.Content, ct);
        await RequireIntegrationAsync(dto.IntegrationId, ct);

        if (await _db.AiPromptSkills.AnyAsync(s => s.Name == name && s.IsActive, ct))
            throw new ConflictException("a skill with this name already exists", "skill_name_taken");

        var now = DateTime.UtcNow;
        var row = new SkillEntity
        {
            AiPromptSkillId = Guid.NewGuid(),
            Name = name,
            Content = dto.Content,
            Priority = dto.Priority ?? 100,
            IntegrationId = dto.IntegrationId,
            CreatedBy = _user.IsAuthenticated ? _user.UserId : null,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.AiPromptSkills.Add(row);
        await _db.SaveChangesAsync(ct);
        _loader.Invalidate();

        // A skill is text that goes straight into the agent's system prompt, so this is
        // the record of what the agent was told to be. The content travels: it is small,
        // and a diff of it is the entire point.
        await _audit.LogAsync("ai_prompt_skill", row.AiPromptSkillId, "create",
            after: Snapshot(row), ct: ct);
        return new CreatedAtActionResult(nameof(GetById), "AiPromptSkill", new { id = row.AiPromptSkillId }, ToResponse(row));
    }

    // Bulk import: one call, many .md files, one result per file.
    //
    // Skills arrive as a directory of markdown — that is how they are written and how
    // they are shared between installations — and importing them one POST at a time
    // means the first security rejection strands the rest half-loaded. Here a file that
    // fails validation fails alone and says so, and the caller gets a per-file verdict
    // rather than an aggregate number that hides which one broke.
    [HttpPost("import")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<ImportSkillsResponse>> Import(
        [FromBody] ImportSkillsRequest dto, CancellationToken ct)
    {
        if (dto.Files.Count == 0) throw new ValidationException("files is required");
        if (dto.Files.Count > MaxImportFiles)
            throw new ValidationException($"at most {MaxImportFiles} files per import");

        await RequireIntegrationAsync(dto.IntegrationId, ct);
        var overwrite = dto.Overwrite ?? false;
        var response = new ImportSkillsResponse();
        var now = DateTime.UtcNow;

        foreach (var file in dto.Files)
        {
            var name = SkillNameFrom(file.Name);
            var result = new ImportSkillResult { Name = name };

            try
            {
                if (name.Length == 0) throw new ValidationException("a file needs a name");
                if (string.IsNullOrWhiteSpace(file.Content)) throw new ValidationException("the file is empty");

                // Same security validation as a single upload: a bulk path that skipped
                // it would be the way around it.
                await ValidateAndRecordAsync(name, file.Content, ct);

                // Whose skill first (its id and integration only); the row, content included, is loaded only
                // when it will be changed. Someone else's owner-only integration's skill is never changed from
                // here, and its id is not shown (skill names are unique, so the name stays taken).
                var holder = await _db.AiPromptSkills.AsNoTracking().Where(s => s.Name == name && s.IsActive)
                    .Select(s => new { s.AiPromptSkillId, s.IntegrationId }).FirstOrDefaultAsync(ct);
                var hiddenExisting = holder?.IntegrationId is { } eid && await _db.IntegrationHiddenFromAsync(eid, _user, ct);
                // The load carries the same rule (ConnectionVisibilityFilters.NotHiddenFrom), so a skill re-linked to a
                // hidden integration, or deactivated, after the check is not loaded and not changed.
                var existing = holder is not null && !hiddenExisting && overwrite
                    ? await _db.AiPromptSkills.Where(s => s.AiPromptSkillId == holder.AiPromptSkillId && s.IsActive)
                        .NotHiddenFrom(_db.Integrations, _user).FirstOrDefaultAsync(ct)
                    : null;

                // Every skip is one body, whoever holds the name: no id, no hint about overwriting (which a
                // hidden holder would never allow). A holder that could not be loaded is skipped the same way.
                if (holder is not null && existing is null)
                {
                    result.Status = "skipped";
                    result.Error = SkillNameExists;
                    response.Skipped++;
                }
                else if (existing is not null)
                {
                    existing.Content = file.Content;
                    // An import without an explicit priority must not reset one that was
                    // tuned by hand.
                    if ((file.Priority ?? dto.Priority) is { } priority) existing.Priority = priority;
                    if (dto.IntegrationId is not null) existing.IntegrationId = dto.IntegrationId;
                    if (_user.IsAuthenticated) existing.CreatedBy = _user.UserId;
                    existing.UpdatedAt = now;

                    result.Status = "updated";
                    result.AiPromptSkillId = existing.AiPromptSkillId;
                    response.Updated++;
                }
                else
                {
                    var row = new SkillEntity
                    {
                        AiPromptSkillId = Guid.NewGuid(),
                        Name = name,
                        Content = file.Content,
                        Priority = file.Priority ?? dto.Priority ?? 100,
                        IntegrationId = dto.IntegrationId,
                        CreatedBy = _user.IsAuthenticated ? _user.UserId : null,
                        IsActive = true,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    _db.AiPromptSkills.Add(row);

                    result.Status = "created";
                    result.AiPromptSkillId = row.AiPromptSkillId;
                    response.Created++;
                }

                // Saved per file so one rejection cannot roll back the files that were
                // already fine — a half-imported directory the caller can finish is
                // better than an all-or-nothing failure on file 40 of 41.
                await _db.SaveChangesAsync(ct);
            }
            catch (DomainException ex)
            {
                result.Status = "failed";
                result.Error = ex.Message;
                response.Failed++;
            }

            response.Results.Add(result);
        }

        if (response.Created > 0 || response.Updated > 0) _loader.Invalidate();
        return response;
    }

    private const int MaxImportFiles = 200;

    // `netbox-troubleshooting.md`, `Netbox Troubleshooting.MD` and a path from a
    // directory upload all name the same skill.
    private static string SkillNameFrom(string? filename)
    {
        var raw = (filename ?? string.Empty).Trim().Replace('\\', '/');
        var last = raw.Contains('/') ? raw[(raw.LastIndexOf('/') + 1)..] : raw;
        if (last.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) last = last[..^3];
        else if (last.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)) last = last[..^9];
        return last.Trim();
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpPut("{id:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<AiPromptSkillResponse>> Update(Guid id, [FromBody] UpdateAiPromptSkill dto, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var before = Snapshot(row);
        if (dto.Name is not null && dto.Name.Trim().Length > 0) row.Name = dto.Name.Trim();
        if (dto.Content is not null)
        {
            await ValidateAndRecordAsync(row.Name, dto.Content, ct);
            row.Content = dto.Content;
        }
        if (dto.Priority is not null) row.Priority = dto.Priority.Value;
        if (dto.ClearIntegration == true) row.IntegrationId = null;
        else if (dto.IntegrationId is not null)
        {
            await RequireIntegrationAsync(dto.IntegrationId, ct);
            row.IntegrationId = dto.IntegrationId;
        }
        if (dto.IsActive is not null) row.IsActive = dto.IsActive.Value;
        // Last editor, not original author — this is the audit trail for "who changed
        // the agent's prompt", which is the question an admin actually asks.
        if (_user.IsAuthenticated) row.CreatedBy = _user.UserId;
        row.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        _loader.Invalidate();

        await _audit.LogAsync("ai_prompt_skill", row.AiPromptSkillId, "update",
            before: before, after: Snapshot(row), ct: ct);

        return ToResponse(row);
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpDelete("{id:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<AiPromptSkillResponse>> Delete(Guid id, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var before = Snapshot(row);
        row.IsActive = false;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _loader.Invalidate();

        await _audit.LogAsync("ai_prompt_skill", row.AiPromptSkillId, "delete", before: before, ct: ct);

        return ToResponse(row);
    }

    private static object Snapshot(SkillEntity s) => new
    {
        name = s.Name,
        priority = s.Priority,
        integration_id = s.IntegrationId,
        content = s.Content,
    };

    // Validate the content, persist the validation record, and reject on error-severity issues.
    private async Task ValidateAndRecordAsync(string name, string content, CancellationToken ct)
    {
        var result = _validator.ValidateSkill(name, content);
        await _recorder.RecordAsync(ValidationRecordEntity.KindSkill, name, result, ct);
        if (!result.Ok)
        {
            var errors = string.Join("; ", result.Issues.Where(i => i.Severity == TemplateSecurityValidator.Error).Select(i => i.Message));
            throw new ValidationException($"skill failed security validation: {errors}");
        }
    }

    internal const string SkillNameExists = "a skill with this name already exists";

    private async Task<SkillEntity> Find(Guid id, CancellationToken ct)
    {
        // Whose first; the row (its content included) is loaded only once the caller may reach it. Someone
        // else's owner-only hub integration's skill is a missing one.
        var key = await _db.AiPromptSkills.AsNoTracking().Where(s => s.AiPromptSkillId == id && s.IsActive)
            .Select(s => new { s.IntegrationId }).FirstOrDefaultAsync(ct);
        if (key is null || (key.IntegrationId is { } iid && await _db.IntegrationHiddenFromAsync(iid, _user, ct)))
            throw new NotFoundException("skill not found");
        // The load carries the same rule, so a skill bound to a hidden integration after the check is not loaded.
        // Deliberately not the live-integration rule: this route is admin-only, and an administrator still reaches a
        // skill whose integration is inactive or deleted (to rebind or remove it), as before. Hidden stays excluded.
        return await _db.AiPromptSkills.Where(s => s.AiPromptSkillId == id && s.IsActive).NotHiddenFrom(_db.Integrations, _user).FirstOrDefaultAsync(ct)
               ?? throw new NotFoundException("skill not found");
    }

    // A skill may be bound only to an integration that exists and that the caller may see: someone else's
    // owner-only hub integration is answered as one that does not exist.
    private async Task RequireIntegrationAsync(Guid? integrationId, CancellationToken ct)
    {
        if (integrationId is not { } id) return;
        if (!await _db.Integrations.Where(i => i.IntegrationId == id && i.IsActive).VisibleTo(_user).AnyAsync(ct))
            throw new ValidationException("integration_id not found");
    }

    private static AiPromptSkillResponse ToResponse(SkillEntity s) => new()
    {
        AiPromptSkillId = s.AiPromptSkillId,
        Name = s.Name,
        Content = s.Content,
        Priority = s.Priority,
        IntegrationId = s.IntegrationId,
        CreatedBy = s.CreatedBy,
        IsActive = s.IsActive,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
    };
}
