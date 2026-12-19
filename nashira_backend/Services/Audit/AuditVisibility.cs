using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Audit;

/// <summary>
/// Which audit rows a reader of the trail may see. Someone else's owner-only hub connection does not exist for an
/// administrator either (T6), so every read of trail rows (the audit API and the chat audit tools) leaves out the rows
/// about it: its create/update snapshots (name, base URL), the gate's records about it, the approvals asked for on it,
/// what was done to its actions (a test bench run names the integration, the action, its method and path), the grants
/// on its tools, and the specs and skills bound to it. Rows are excluded by entity id, children inactive, retired or
/// revoked included. A spec's own owner and visibility columns are not consulted: a spec has no origin, so it is
/// never a hub connection itself, and every other read reaches it through its integration's visibility.
/// <para>
/// A spec or skill is classified by the integration it is bound to now, not when a row was written: unbinding one
/// from a hidden integration (or binding it to one) shows (or hides) its older rows with it.
/// </para>
/// <para>
/// The rule hides rows by key, so a writer whose row is about something hidden keys it by that thing: a chat tool's
/// "agent.tool" row by the caller's own owner-only connection, skill, spec or permission target the call acts on
/// (ToolAuditTarget; a record hidden from the caller is a missing one there, so a call naming it is recorded as a call
/// naming nothing; a change to records other readers can see stays unkeyed), an approval mismatch by the approval or else the call's connection, a skill import by each skill.
/// A row with no entity id is shown to every reader.
/// </para>
/// <para>
/// Only reads of row content carry this. Verifying the hash chain reads every row, hidden ones included (a filtered
/// chain cannot be verified), and answers with counts and fixed text, never with a row's content.
/// </para>
/// </summary>
public static class AuditVisibility
{
    public static async Task<IQueryable<AuditEvent>> VisibleToAsync(
        this IQueryable<AuditEvent> q, AppDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var integrations = await db.Integrations.AsNoTracking()
            .Where(i => i.Origin == ConnectionOrigin.Hub)
            .Select(i => new ConnectionRef(ConnectionKind.Api, i.IntegrationId, i.Name,
                i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled))
            .ToListAsync(ct);
        var servers = await db.McpServers.AsNoTracking()
            .Where(s => s.Origin == ConnectionOrigin.Hub)
            .Select(s => new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name,
                s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled))
            .ToListAsync(ct);
        var hiddenIntegrationIds = integrations.Where(c => !ConnectionAccess.CanSee(c, user)).Select(c => c.Id).ToList();
        var hiddenServerIds = servers.Where(c => !ConnectionAccess.CanSee(c, user)).Select(c => c.Id).ToList();
        if (hiddenIntegrationIds.Count == 0 && hiddenServerIds.Count == 0) return q;
        var connectionIds = hiddenIntegrationIds.Concat(hiddenServerIds).ToList();

        var approvalIds = await db.CallApprovals.AsNoTracking()
            .Where(a => connectionIds.Contains(a.ConnectionId))
            .Select(a => a.ApprovalId)
            .ToListAsync(ct);
        var grantIds = await db.ToolGrants.AsNoTracking()
            .Where(g => (g.ConnectionKind == ConnectionKind.Api && hiddenIntegrationIds.Contains(g.ConnectionId))
                        || (g.ConnectionKind == ConnectionKind.Mcp && hiddenServerIds.Contains(g.ConnectionId)))
            .Select(g => g.ToolGrantId)
            .ToListAsync(ct);
        var actionIds = await db.IntegrationActions.AsNoTracking()
            .Where(a => hiddenIntegrationIds.Contains(a.IntegrationId))
            .Select(a => a.IntegrationActionId)
            .ToListAsync(ct);
        var specIds = await db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IntegrationId != null && hiddenIntegrationIds.Contains(s.IntegrationId.Value))
            .Select(s => s.AiApiSpecId)
            .ToListAsync(ct);
        var skillIds = await db.AiPromptSkills.AsNoTracking()
            .Where(s => s.IntegrationId != null && hiddenIntegrationIds.Contains(s.IntegrationId.Value))
            .Select(s => s.AiPromptSkillId)
            .ToListAsync(ct);

        var hidden = connectionIds.Concat(approvalIds).Concat(grantIds).Concat(actionIds).Concat(specIds).Concat(skillIds)
            .Select(id => (Guid?)id).ToList();
        return q.Where(a => a.EntityId == null || !hidden.Contains(a.EntityId));
    }
}
