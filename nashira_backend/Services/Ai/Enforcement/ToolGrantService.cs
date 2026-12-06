using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Enforcement;

public sealed record ToolView(string Name, string ToolSha256, string Tier, string HeuristicTier, string TierSource, bool Quarantined);

public sealed record GrantView(Guid GrantId, string ToolName, Guid? PrincipalUserId, Guid GrantedBy, string GrantedToolSha256, bool Current, DateTime CreatedAt);

public sealed record ConnectionToolsView(string Kind, Guid ConnectionId, string? ManifestSha256, IReadOnlyList<ToolView> Tools, IReadOnlyList<GrantView> Grants);

/// <summary>
/// Per-tool grants and tier overrides on hub connections. Every check comes before any write: the
/// connection must be a hub connection this user may manage (an owner-only connection of someone
/// else does not exist), and the tool must be in the active manifest. Each change is staged with its
/// required audit row and both are saved together, so an audit failure undoes the change.
/// </summary>
public sealed class ToolGrantService
{
    public const string ToolNotGrantableCode = "tool_not_grantable";
    public const string TierLowerRequiresAdminCode = "tier_lower_requires_admin";

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IAuditLogger _audit;

    public ToolGrantService(AppDbContext db, ICurrentUser user, IAuditLogger audit)
    {
        _db = db;
        _user = user;
        _audit = audit;
    }

    private async Task<ConnectionRef> ManagedHubConnectionAsync(Guid connectionId, CancellationToken ct)
    {
        var c = await ConnectionAccess.FindAsync(_db, connectionId, ct);
        if (c is null || !c.IsHub || !ConnectionAccess.CanSee(c, _user))
            throw new NotFoundException("connection not found", ToolCallRefusal.NotFound);
        if (!ConnectionAccess.CanManage(c, _user))
            throw new ForbiddenException("only the connection's owner or an administrator may change its tools");
        return c;
    }

    private Task<ToolManifestEntry?> ActiveEntryAsync(ConnectionRef c, string tool, CancellationToken ct) =>
        _db.ToolManifests.AsNoTracking()
            .Where(m => m.ConnectionKind == c.Kind && m.ConnectionId == c.Id && m.Status == ToolManifestStatus.Active)
            .SelectMany(m => m.Entries)
            .FirstOrDefaultAsync(e => e.ToolName == tool, ct);

    public async Task<ConnectionToolsView> ListAsync(Guid connectionId, CancellationToken ct)
    {
        var c = await ManagedHubConnectionAsync(connectionId, ct);
        var manifest = await _db.ToolManifests.AsNoTracking().Include(m => m.Entries)
            .FirstOrDefaultAsync(m => m.ConnectionKind == c.Kind && m.ConnectionId == c.Id && m.Status == ToolManifestStatus.Active, ct);
        var policies = await _db.ToolPolicies.AsNoTracking()
            .Where(p => p.ConnectionKind == c.Kind && p.ConnectionId == c.Id)
            .ToDictionaryAsync(p => p.ToolName, StringComparer.Ordinal, ct);
        var tools = (manifest?.Entries ?? [])
            .OrderBy(e => e.ToolName, StringComparer.Ordinal)
            .Select(e => policies.TryGetValue(e.ToolName, out var p)
                ? new ToolView(e.ToolName, e.ToolSha256, p.RiskTier, p.HeuristicTier, p.TierSource, p.Quarantined)
                : new ToolView(e.ToolName, e.ToolSha256, ToolRiskTier.Write, ToolRiskTier.Write, ToolTierSource.Heuristic, true))
            .ToList();
        var hashes = tools.ToDictionary(t => t.Name, t => t.ToolSha256, StringComparer.Ordinal);
        var grants = (await _db.ToolGrants.AsNoTracking()
                .Where(g => g.ConnectionKind == c.Kind && g.ConnectionId == c.Id && g.RevokedAt == null)
                .ToListAsync(ct))
            .OrderBy(g => g.ToolName, StringComparer.Ordinal)
            .Select(g => new GrantView(g.ToolGrantId, g.ToolName, g.PrincipalUserId, g.GrantedBy, g.GrantedToolSha256,
                hashes.TryGetValue(g.ToolName, out var h) && h == g.GrantedToolSha256, g.CreatedAt))
            .ToList();
        return new ConnectionToolsView(c.Kind, c.Id, manifest?.ManifestSha256, tools, grants);
    }

    /// <summary>
    /// Grants (or, with <paramref name="granted"/> false, revokes) one tool to one principal: a user,
    /// or with a null principal everyone a shared connection is shared with (admin only).
    /// </summary>
    public async Task<GrantView?> SetGrantAsync(Guid connectionId, string tool, Guid? principalUserId, bool granted, CancellationToken ct)
    {
        var c = await ManagedHubConnectionAsync(connectionId, ct);
        if (principalUserId == Guid.Empty) throw new ValidationException("principal_user_id must be a user id or null");
        if (principalUserId is null)
        {
            if (!ConnectionAccess.IsAdmin(_user))
                throw new ForbiddenException("only an administrator may enable a tool for everyone");
            if (c.Visibility != ConnectionVisibility.Shared)
                throw new ValidationException("an owner-only connection can only be enabled for its owner");
        }
        else if (c.Visibility != ConnectionVisibility.Shared && principalUserId != c.OwnerUserId)
        {
            throw new ValidationException("an owner-only connection can only be enabled for its owner");
        }

        var live = await _db.ToolGrants
            .Where(g => g.ConnectionKind == c.Kind && g.ConnectionId == c.Id && g.ToolName == tool
                        && g.PrincipalUserId == principalUserId && g.RevokedAt == null)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;

        if (!granted)
        {
            if (live.Count == 0) return null;
            foreach (var g in live) g.RevokedAt = now;
            await AuditOrRevertAsync(HybridAuditEvents.Grant.EntityType, live[0].ToolGrantId, HybridAuditEvents.Grant.Cleared,
                new { connection_kind = c.Kind, connection_id = c.Id, tool, principal_user_id = principalUserId }, live, ct);
            return null;
        }

        var entry = await ActiveEntryAsync(c, tool, ct)
            ?? throw new NotFoundException("the tool is not in this connection's current tool list", ToolCallRefusal.ManifestMismatch);
        var policy = await _db.ToolPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.ConnectionKind == c.Kind && p.ConnectionId == c.Id && p.ToolName == tool, ct);
        if (policy is null || policy.Quarantined || policy.RiskTier == ToolRiskTier.Blocked)
            throw new ValidationException("this tool is quarantined or blocked and cannot be enabled", ToolNotGrantableCode);

        var current = live.FirstOrDefault(g => g.GrantedToolSha256 == entry.ToolSha256);
        if (current is not null && live.Count == 1) return ToView(current, true);

        foreach (var g in live) g.RevokedAt = now;
        var grant = new ToolGrant
        {
            ToolGrantId = Guid.NewGuid(), ConnectionKind = c.Kind, ConnectionId = c.Id, ToolName = tool,
            PrincipalUserId = principalUserId, GrantedBy = _user.UserId, GrantedToolSha256 = entry.ToolSha256, CreatedAt = now,
        };
        _db.ToolGrants.Add(grant);
        await AuditOrRevertAsync(HybridAuditEvents.Grant.EntityType, grant.ToolGrantId, HybridAuditEvents.Grant.Set,
            new { connection_kind = c.Kind, connection_id = c.Id, tool, principal_user_id = principalUserId, tool_sha256 = entry.ToolSha256 },
            [.. live, grant], ct);
        return ToView(grant, true);
    }

    /// <summary>
    /// Overrides a tool's tier. Raising is open to whoever may manage the connection; lowering (and
    /// any change away from "blocked") needs an administrator.
    /// </summary>
    public async Task<ToolView> SetTierAsync(Guid connectionId, string tool, string tier, CancellationToken ct)
    {
        var c = await ManagedHubConnectionAsync(connectionId, ct);
        if (!ToolRiskTier.All.Contains(tier)) throw new ValidationException("tier must be read, write, destructive or blocked");
        var entry = await ActiveEntryAsync(c, tool, ct)
            ?? throw new NotFoundException("the tool is not in this connection's current tool list", ToolCallRefusal.ManifestMismatch);
        var policy = await _db.ToolPolicies
            .FirstOrDefaultAsync(p => p.ConnectionKind == c.Kind && p.ConnectionId == c.Id && p.ToolName == tool, ct)
            ?? throw new NotFoundException("the tool has no policy yet; sync the connection", ToolCallRefusal.ManifestMismatch);

        var before = policy.RiskTier;
        var admin = ConnectionAccess.IsAdmin(_user);
        if (ToolRiskTier.Rank(tier) < ToolRiskTier.Rank(before) && !admin)
            throw new ForbiddenException("only an administrator may lower a tool's tier", TierLowerRequiresAdminCode);
        if (tier == before) return ToView(entry, policy);

        policy.RiskTier = tier;
        policy.TierSource = admin ? ToolTierSource.Admin : ToolTierSource.Owner;
        // What the admin saw: a later sync lifts the override only above this.
        policy.AdminBaselineTier = admin ? policy.HeuristicTier : null;
        policy.UpdatedAt = DateTime.UtcNow;
        await AuditOrRevertAsync(HybridAuditEvents.Tier.EntityType, c.Id, HybridAuditEvents.Tier.Overridden,
            new { connection_kind = c.Kind, connection_id = c.Id, tool, before, after = tier, tool_sha256 = entry.ToolSha256 }, [policy], ct);
        return ToView(entry, policy);
    }

    // The required audit commits the staged change with it. When it fails nothing was saved, and the
    // staged rows are taken back out of the shared change tracker, so a later save in the same scope
    // cannot persist an unaudited change.
    private async Task AuditOrRevertAsync(string entityType, Guid entityId, string action, object after,
        IEnumerable<object> staged, CancellationToken ct)
    {
        try
        {
            await _audit.LogRequiredAsync(entityType, entityId, action, after, ct);
        }
        catch
        {
            foreach (var row in staged) Revert(_db.Entry(row));
            throw;
        }
    }

    private static void Revert(EntityEntry entry)
    {
        if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        else if (entry.State == EntityState.Modified)
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
        }
    }

    private static GrantView ToView(ToolGrant g, bool current) =>
        new(g.ToolGrantId, g.ToolName, g.PrincipalUserId, g.GrantedBy, g.GrantedToolSha256, current, g.CreatedAt);

    private static ToolView ToView(ToolManifestEntry e, ToolPolicy p) =>
        new(e.ToolName, e.ToolSha256, p.RiskTier, p.HeuristicTier, p.TierSource, p.Quarantined);
}
