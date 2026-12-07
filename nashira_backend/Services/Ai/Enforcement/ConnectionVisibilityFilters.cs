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

    public static bool HiddenFrom(this IntegrationEntity i, ICurrentUser user) =>
        i.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled), user);
}
