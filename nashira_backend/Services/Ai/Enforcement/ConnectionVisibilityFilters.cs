using nashira_backend.Data.Models;
using nashira_backend.Services.Identity;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>
/// The catalog reads' form of <see cref="ConnectionAccess.CanSee"/>: a hub connection is listed or found
/// only by a caller who may see it (shared, or their own). Legacy connections are seen as before.
/// </summary>
public static class ConnectionVisibilityFilters
{
    public static IQueryable<McpServer> VisibleTo(this IQueryable<McpServer> q, ICurrentUser user)
    {
        var signedIn = user.IsAuthenticated;
        var userId = signedIn ? user.UserId : Guid.Empty;
        return q.Where(s => s.Origin != ConnectionOrigin.Hub
                            || (signedIn && (s.Visibility == ConnectionVisibility.Shared || s.OwnerUserId == userId)));
    }

    public static IQueryable<IntegrationEntity> VisibleTo(this IQueryable<IntegrationEntity> q, ICurrentUser user)
    {
        var signedIn = user.IsAuthenticated;
        var userId = signedIn ? user.UserId : Guid.Empty;
        return q.Where(i => i.Origin != ConnectionOrigin.Hub
                            || (signedIn && (i.Visibility == ConnectionVisibility.Shared || i.OwnerUserId == userId)));
    }

    public static bool HiddenFrom(this McpServer s, ICurrentUser user) =>
        s.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled), user);

    /// <summary>
    /// The live MCP server with this exact name for this caller. Names are unique per audience, so someone
    /// else's owner-only server may share a name with one the caller sees: a server the caller may see wins
    /// (lowest id first); someone else's owner-only one only when no visible server has the name, so the gate
    /// records the refusal and the call is answered as for a missing server. No caller sees no hub server.
    /// </summary>
    public static async Task<McpServer?> McpServerByNameAsync(Data.Db.AppDbContext db, ICurrentUser? user, string name, CancellationToken ct)
    {
        var rows = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(db.McpServers).Where(s => s.IsActive && s.Name == name), ct);
        return rows
            .OrderBy(s => user is null ? s.Origin == ConnectionOrigin.Hub : s.HiddenFrom(user))
            .ThenBy(s => s.McpServerId)
            .FirstOrDefault();
    }

    /// <summary>
    /// A spec the caller must not reach by id or name: bound to someone else's owner-only hub integration, or
    /// to an integration that is gone or inactive (then nothing says whose it was; absent, as the resolution
    /// treats it). An unbound spec is seen as before.
    /// </summary>
    public static Task<bool> SpecHiddenFromAsync(this Data.Db.AppDbContext db, AiApiSpec spec, ICurrentUser user, CancellationToken ct) =>
        db.SpecHiddenFromAsync(spec.IntegrationId, user, ct);

    /// <summary>The same, from the spec's integration id alone (so the spec row need not be read first).</summary>
    public static async Task<bool> SpecHiddenFromAsync(this Data.Db.AppDbContext db, Guid? integrationId, ICurrentUser user, CancellationToken ct)
    {
        if (integrationId is not { } id) return false;
        var integration = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(db.Integrations), i => i.IntegrationId == id, ct);
        return integration is null || !integration.IsActive || integration.HiddenFrom(user);
    }

    /// <summary>
    /// Whether this integration id names someone else's owner-only hub integration (active or not). A row
    /// that does not exist is not hidden: the caller decides what a missing one means.
    /// </summary>
    public static async Task<bool> IntegrationHiddenFromAsync(this Data.Db.AppDbContext db, Guid integrationId, ICurrentUser user, CancellationToken ct)
    {
        var integration = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(db.Integrations), i => i.IntegrationId == integrationId, ct);
        return integration is not null && integration.HiddenFrom(user);
    }

    public static bool HiddenFrom(this IntegrationEntity i, ICurrentUser user) =>
        i.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled), user);
}
