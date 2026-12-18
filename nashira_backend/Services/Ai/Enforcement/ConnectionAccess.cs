using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>A connection as the enforcement sees it: no secrets, only what access decisions need.</summary>
public sealed record ConnectionRef(
    string Kind, Guid Id, string Name, Guid? OwnerUserId, string Visibility, string TrustState, string Origin, bool Enabled)
{
    public bool IsHub => Origin == ConnectionOrigin.Hub;
}

/// <summary>
/// Who may use and who may manage a connection. An owner-only connection exists only for its owner:
/// anyone else (an admin included) is told it does not exist. A shared connection may be used by
/// anyone the role gate lets through, and managed by its owner or an admin.
/// </summary>
public static class ConnectionAccess
{
    public const string AdminRole = "admin";

    public static bool IsAdmin(ICurrentUser user) =>
        user.IsAuthenticated && user.Roles.Any(r => string.Equals(r, AdminRole, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The user id that may claim ownership of a connection (or a personal grant): the caller's own, or none when the
    /// caller is not signed in or runs content another user wrote (<see cref="ICurrentUser.ActsForOthers"/>). A run
    /// fired by someone's trigger but edited by someone else must not reach that person's owner-only connections.
    /// </summary>
    public static Guid? OwnerIdentity(ICurrentUser user) =>
        user.IsAuthenticated && !user.ActsForOthers ? user.UserId : null;

    public static bool IsOwner(ConnectionRef c, ICurrentUser user) =>
        OwnerIdentity(user) is { } me && c.OwnerUserId is { } owner && owner == me;

    /// <summary>False means "not found" to this user: nothing about the connection may be revealed.</summary>
    public static bool CanSee(ConnectionRef c, ICurrentUser user) =>
        user.IsAuthenticated && (c.Visibility == ConnectionVisibility.Shared || IsOwner(c, user));

    public static bool CanUse(ConnectionRef c, ICurrentUser user) => user.IsAuthenticated && CanSee(c, user);

    public static bool CanManage(ConnectionRef c, ICurrentUser user) =>
        CanSee(c, user) && (IsOwner(c, user) || (c.Visibility == ConnectionVisibility.Shared && IsAdmin(user)));

    /// <summary>The active MCP server or API integration with this id, read without tracking and without secrets.</summary>
    public static async Task<ConnectionRef?> FindAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var mcp = await db.McpServers.AsNoTracking()
            .Where(s => s.McpServerId == id && s.IsActive)
            .Select(s => new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled))
            .FirstOrDefaultAsync(ct);
        if (mcp is not null) return mcp;
        return await db.Integrations.AsNoTracking()
            .Where(i => i.IntegrationId == id && i.IsActive)
            .Select(i => new ConnectionRef(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled))
            .FirstOrDefaultAsync(ct);
    }
}
