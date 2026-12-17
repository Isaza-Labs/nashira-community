using nashira_backend.Services.Ai.Enforcement;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;

namespace nashira_backend.Services.Audit;

public sealed record RestoreResult(string EntityType, Guid EntityId, string? Name);

// Undoes a soft delete: flips IsActive back on for the record a delete audit event
// points at. Deliberately map-driven rather than reflective over every DbSet — only
// entity types whose delete endpoints are known to be soft (IsActive = false) are
// restorable, so a type missing here fails as "cannot be restored" instead of
// resurrecting something whose controller never expected to see it again.
public sealed class EntityRestoreService
{
    private static readonly Dictionary<string, Type> Restorable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["credential"] = typeof(Credential),
        ["secret"] = typeof(Secret),
        ["user"] = typeof(User),
        ["profile"] = typeof(Profile),
        ["ai_provider"] = typeof(AIProvider),
        ["integration"] = typeof(Data.Models.Integration),
        ["integration_action"] = typeof(IntegrationAction),
        ["mcp_server"] = typeof(McpServer),
        ["ai_api_spec"] = typeof(AiApiSpec),
        ["ai_prompt_skill"] = typeof(AiPromptSkill),
        ["policy"] = typeof(Data.Models.Policy),
        ["device"] = typeof(Device),
        ["device_pool"] = typeof(DevicePool),
        ["inventory_source"] = typeof(InventorySource),
        ["workflow"] = typeof(Data.Models.Workflow),
        ["workflow_trigger"] = typeof(WorkflowTrigger),
        ["snippet"] = typeof(Snippet),
        ["vendor_command"] = typeof(VendorCommand),
        ["allowed_python_module"] = typeof(AllowedPythonModule),
        ["email_channel"] = typeof(EmailChannel),
        ["notification_channel"] = typeof(NotificationChannel),
        ["notification_channel"] = typeof(NotificationChannel),
        ["git_repository"] = typeof(GitRepository),
        ["knowledge_article"] = typeof(KnowledgeArticle),
        ["agent_learning"] = typeof(AgentLearning),
        ["ai_conversation"] = typeof(AIConversation),
        // Rows written before the filter mapped this controller carry the raw
        // snake-cased controller name; both spellings point at the same table.
        ["ai_conversations"] = typeof(AIConversation),
    };

    private readonly AppDbContext _db;
    private readonly Identity.ICurrentUser _user;

    public EntityRestoreService(AppDbContext db, Identity.ICurrentUser user)
    {
        _db = db;
        _user = user;
    }

    public static bool CanRestore(string entityType) => Restorable.ContainsKey(entityType);

    public async Task<RestoreResult> RestoreAsync(string entityType, Guid entityId, CancellationToken ct)
    {
        if (!Restorable.TryGetValue(entityType, out var clr))
            throw new ValidationException(
                $"entity type '{entityType}' cannot be restored — it is not a soft-deleted record");

        // FindAsync resolves the primary key from EF metadata, so one call covers
        // every mapped type without a per-entity key-name switch.
        // Whose first, from the ownership columns only; the record is loaded only once the caller may reach it.
        if (await HiddenAsync(entityType, entityId, ct))
            throw new NotFoundException("record not found — it may have been permanently removed");
        var entity = await LoadAsync(entityType, clr, entityId, ct);
        if (entity is not BaseModel row)
            throw new NotFoundException("record not found — it may have been permanently removed");
        if (row.IsActive)
            throw new ConflictException("the record is already active; nothing to restore");

        row.IsActive = true;
        row.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.CheckViolation })
        {
            // A check constraint, not a name: the row may not be live as it is (an owner-only hub connection with no
            // owner, for one). Saying "rename the other record" here would send the operator after the wrong thing.
            _db.Entry(row).State = EntityState.Unchanged;
            row.IsActive = false;
            throw new ConflictException(
                "the record cannot be restored as it is: it breaks a rule a live record must meet "
                + "(for example, an owner-only connection with no owner)");
        }
        catch (DbUpdateException)
        {
            // Most types keep name/slug unique among ACTIVE rows only, so a live
            // record created after the delete can now hold the name. Surfaced as a
            // conflict the operator can act on, not a 500.
            _db.Entry(row).State = EntityState.Unchanged;
            row.IsActive = false;
            throw new ConflictException(
                "restoring collides with an active record that now uses the same unique name or slug — "
                + "rename or delete that record first");
        }
        // A conversation comes back whole: its attachments were soft-deleted with it
        // (see AiConversationsController.Delete) precisely so this can undo them.
        if (row is AIConversation conv)
        {
            var attachments = await _db.ConversationAttachments
                .Where(a => a.ConversationId == conv.AIConversationId && !a.IsActive)
                .ToListAsync(ct);
            foreach (var a in attachments)
            {
                a.IsActive = true;
                a.UpdatedAt = DateTime.UtcNow;
            }
            if (attachments.Count > 0) await _db.SaveChangesAsync(ct);
        }

        return new RestoreResult(entityType, entityId, NameOf(row));
    }

    // Someone else's owner-only hub connection, or an action, spec or skill bound to one: answered exactly
    // as a record that does not exist, before anything changes.
    private async Task<bool> HiddenAsync(string entityType, Guid id, CancellationToken ct)
    {
        switch (entityType.ToLowerInvariant())
        {
            case "mcp_server":
                return await _db.McpServerHiddenFromAsync(id, _user, ct);
            case "integration":
                return await _db.IntegrationHiddenFromAsync(id, _user, ct);
        }
        Guid? owner = entityType.ToLowerInvariant() switch
        {
            "integration_action" => await _db.IntegrationActions.Where(a => a.IntegrationActionId == id).Select(a => (Guid?)a.IntegrationId).FirstOrDefaultAsync(ct),
            "ai_api_spec" => await _db.AiApiSpecs.Where(s => s.AiApiSpecId == id).Select(s => s.IntegrationId).FirstOrDefaultAsync(ct),
            "ai_prompt_skill" => await _db.AiPromptSkills.Where(s => s.AiPromptSkillId == id).Select(s => s.IntegrationId).FirstOrDefaultAsync(ct),
            _ => null,
        };
        return owner is { } integrationId && await _db.IntegrationHiddenFromAsync(integrationId, _user, ct);
    }

    // The record, tracked, for the change below. A hub connection, or an action, spec or skill bound to one, is loaded by a
    // query that carries the visibility rule of the check above (someone else's owner-only hub integration or server,
    // active or not, is never selected), so a record re-linked or hidden after the check is not loaded and not restored:
    // it answers as a missing one. Every other type has no owner to check and is found by its key as before.
    private async Task<object?> LoadAsync(string entityType, Type clr, Guid id, CancellationToken ct) =>
        entityType.ToLowerInvariant() switch
        {
            "mcp_server" => await _db.McpServers.Where(s => s.McpServerId == id).VisibleTo(_user).FirstOrDefaultAsync(ct),
            "integration" => await _db.Integrations.Where(i => i.IntegrationId == id).VisibleTo(_user).FirstOrDefaultAsync(ct),
            "integration_action" => await _db.IntegrationActions.Where(a => a.IntegrationActionId == id)
                .NotHiddenFrom(_db.Integrations, _user).FirstOrDefaultAsync(ct),
            "ai_api_spec" => await _db.AiApiSpecs.Where(s => s.AiApiSpecId == id).NotHiddenFrom(_db.Integrations, _user).FirstOrDefaultAsync(ct),
            "ai_prompt_skill" => await _db.AiPromptSkills.Where(s => s.AiPromptSkillId == id).NotHiddenFrom(_db.Integrations, _user).FirstOrDefaultAsync(ct),
            _ => await _db.FindAsync(clr, [id], ct),
        };

    // Best-effort display name for the toast and the audit row; each entity names
    // itself differently and none of this is load-bearing.
    private static string? NameOf(object row)
    {
        var t = row.GetType();
        foreach (var prop in (string[])["Name", "Username", "DeviceName", "Title", "Slug"])
            if (t.GetProperty(prop)?.GetValue(row) is string s && s.Length > 0)
                return s;
        return null;
    }
}
