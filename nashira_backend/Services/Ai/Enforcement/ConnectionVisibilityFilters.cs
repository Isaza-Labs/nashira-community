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
        var owns = ConnectionAccess.OwnerIdentity(user) is not null;
        var userId = ConnectionAccess.OwnerIdentity(user) ?? Guid.Empty;
        return q.Where(s => s.Origin != ConnectionOrigin.Hub
                            || (signedIn && (s.Visibility == ConnectionVisibility.Shared || (owns && s.OwnerUserId == userId))));
    }

    public static IQueryable<IntegrationEntity> VisibleTo(this IQueryable<IntegrationEntity> q, ICurrentUser user)
    {
        var signedIn = user.IsAuthenticated;
        var owns = ConnectionAccess.OwnerIdentity(user) is not null;
        var userId = ConnectionAccess.OwnerIdentity(user) ?? Guid.Empty;
        return q.Where(i => i.Origin != ConnectionOrigin.Hub
                            || (signedIn && (i.Visibility == ConnectionVisibility.Shared || (owns && i.OwnerUserId == userId))));
    }

    /// <summary>
    /// The specs a caller may reach: unbound, or bound to a live integration the caller may see (legacy integrations as
    /// before; no caller sees no hub integration). The same rule as <see cref="SpecHiddenFromAsync(Data.Db.AppDbContext, AiApiSpec, ICurrentUser, CancellationToken)"/>,
    /// as a filter the query that reads a spec carries, so a hidden spec's content and credentials are never selected.
    /// </summary>
    public static IQueryable<AiApiSpec> VisibleTo(this IQueryable<AiApiSpec> q, IQueryable<IntegrationEntity> integrations, ICurrentUser? user)
    {
        var live = integrations.Where(i => i.IsActive);
        live = user is null ? live.Where(i => i.Origin != ConnectionOrigin.Hub) : live.VisibleTo(user);
        return q.Where(s => s.IntegrationId == null || live.Any(i => i.IntegrationId == s.IntegrationId));
    }

    /// <summary>
    /// The specs whose integration is not someone else's owner-only hub integration (active or not): the rule of
    /// <see cref="IntegrationHiddenFromAsync"/> as a filter the query that loads a spec carries, so a spec bound to a
    /// hidden integration when it is read is never selected. Unbound specs, and specs whose integration row is gone,
    /// are reachable as before.
    /// <para>
    /// A deliberate exception, for the admin-only spec and skill routes, the admin skill tools (list, get, update and
    /// delete_skill), restore and skill import, and nothing else: an administrator can still read and manage a spec or
    /// skill whose integration is inactive or gone (to rebind or remove it), exactly as before these filters existed. A
    /// hidden integration's specs and skills stay excluded for administrators too, and nothing is reachable here that
    /// those paths did not already reach. Every other load (the spec tools, the catalogs, the executor) uses
    /// <see cref="VisibleTo(IQueryable{AiApiSpec}, IQueryable{IntegrationEntity}, ICurrentUser?)"/>, which needs a live
    /// integration.
    /// </para>
    /// </summary>
    public static IQueryable<AiApiSpec> NotHiddenFrom(this IQueryable<AiApiSpec> q, IQueryable<IntegrationEntity> integrations, ICurrentUser user)
    {
        var hidden = HiddenOnes(integrations, user);
        return q.Where(s => s.IntegrationId == null || !hidden.Any(i => i.IntegrationId == s.IntegrationId));
    }

    /// <summary>The same for skills, with the same admin-routes-only exception for an inactive or deleted integration.</summary>
    public static IQueryable<AiPromptSkill> NotHiddenFrom(this IQueryable<AiPromptSkill> q, IQueryable<IntegrationEntity> integrations, ICurrentUser user)
    {
        var hidden = HiddenOnes(integrations, user);
        return q.Where(s => s.IntegrationId == null || !hidden.Any(i => i.IntegrationId == s.IntegrationId));
    }

    /// <summary>The same for catalogued actions (restore): never an action of someone else's owner-only hub integration.</summary>
    public static IQueryable<IntegrationAction> NotHiddenFrom(this IQueryable<IntegrationAction> q, IQueryable<IntegrationEntity> integrations, ICurrentUser user)
    {
        var hidden = HiddenOnes(integrations, user);
        return q.Where(a => !hidden.Any(i => i.IntegrationId == a.IntegrationId));
    }

    // Someone else's owner-only hub integrations, active or not (no caller sees any hub integration).
    private static IQueryable<IntegrationEntity> HiddenOnes(IQueryable<IntegrationEntity> q, ICurrentUser user)
    {
        var signedIn = user.IsAuthenticated;
        var owns = ConnectionAccess.OwnerIdentity(user) is not null;
        var userId = ConnectionAccess.OwnerIdentity(user) ?? Guid.Empty;
        return q.Where(i => i.Origin == ConnectionOrigin.Hub
                            && !(signedIn && (i.Visibility == ConnectionVisibility.Shared || (owns && i.OwnerUserId == userId))));
    }

    public static bool HiddenFrom(this McpServer s, ICurrentUser user) =>
        s.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled), user);

    /// <summary>
    /// The live MCP server with this exact name for this caller. Names are unique per audience, so someone
    /// else's owner-only server may share a name with one the caller sees: the server the caller may see wins;
    /// two visible ones are ambiguous (none is returned, see <see cref="LookupMcpServerAsync"/>); someone else's
    /// owner-only one (lowest id) only when no visible server has the name, so the gate records the refusal
    /// and the call is answered as for a missing server. No caller sees no hub server.
    /// </summary>
    public static async Task<McpServer?> McpServerByNameAsync(Data.Db.AppDbContext db, ICurrentUser? user, string name, CancellationToken ct) =>
        (await LookupMcpServerAsync(db, user, name, ct)).Server;

    /// <summary>What a name reaches: a server, or ambiguous (two servers the caller may see share it: never guessed).</summary>
    public sealed record McpLookup(McpServer? Server, bool Ambiguous);

    /// <summary>
    /// The lookup behind <see cref="McpServerByNameAsync"/>. Only servers the caller may see count: two of them
    /// with the name are ambiguous (no server); one is the answer; with none, someone else's owner-only server
    /// with the name (lowest id) is returned so the gate can record its refusal, and it never makes a name
    /// ambiguous.
    /// </summary>
    public static async Task<McpLookup> LookupMcpServerAsync(Data.Db.AppDbContext db, ICurrentUser? user, string name, CancellationToken ct)
    {
        // Decided from the ownership columns: no server's configuration or credentials are read until one is
        // the answer, and a hidden server's never are.
        var heads = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.McpServers.Where(s => s.IsActive && s.Name == name).Select(ServerHeadColumns), ct);
        var visible = heads.Where(h => user is null ? h.Origin != ConnectionOrigin.Hub : !Hidden(h.Ownership, user)).ToList();
        // Names are unique per audience, so a shared server created later may take the name of the caller's own private
        // one. The caller's own server wins over shared ones: otherwise anyone who may create a shared server could make
        // the owner's chats and workflows stop resolving theirs.
        if (visible.Count > 1 && user is not null && ConnectionAccess.OwnerIdentity(user) is { } me)
        {
            var own = visible.Where(h => h.Origin == ConnectionOrigin.Hub && h.Visibility == ConnectionVisibility.OwnerOnly
                                         && h.OwnerUserId == me).ToList();
            if (own.Count == 1) visible = own;
        }
        if (visible.Count > 1) return new McpLookup(null, Ambiguous: true);
        if (visible.Count == 1)
        {
            // Loaded only if it is live and the caller may see it when it is read: the query that loads it carries
            // the caller's visibility (no caller: legacy servers only), not the decision above. Hidden, deactivated
            // or deleted since: no server, as for a name that names none.
            var id = visible[0].McpServerId;
            var reload = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(db.McpServers)
                .Where(s => s.McpServerId == id && s.IsActive);
            reload = user is null ? reload.Where(s => s.Origin != ConnectionOrigin.Hub) : reload.VisibleTo(user);
            return new McpLookup(await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(reload, ct), Ambiguous: false);
        }
        // Hidden only: the row the gate refuses, built from its ownership columns alone.
        return new McpLookup(heads.OrderBy(h => h.McpServerId).Select(ToServer).FirstOrDefault(), Ambiguous: false);
    }

    /// <summary>
    /// A server's id, name and ownership columns as an unattached row (no configuration, no credentials):
    /// enough for a visibility decision and for the gate, which looks at nothing else.
    /// </summary>
    public static async Task<McpServer?> McpServerHeadAsync(Data.Db.AppDbContext db, Guid id, CancellationToken ct)
    {
        var head = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.McpServers.Where(s => s.McpServerId == id && s.IsActive).Select(ServerHeadColumns), ct);
        return head is null ? null : ToServer(head);
    }

    private sealed record ServerHead(Guid McpServerId, string Name, Guid? OwnerUserId, string Visibility, string TrustState, string Origin, bool Enabled)
    {
        public Ownership Ownership => new(true, Origin, OwnerUserId, Visibility);
    }

    private static readonly System.Linq.Expressions.Expression<Func<McpServer, ServerHead>> ServerHeadColumns =
        s => new ServerHead(s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled);

    private static McpServer ToServer(ServerHead h) => new()
    {
        McpServerId = h.McpServerId, Name = h.Name, OwnerUserId = h.OwnerUserId, Visibility = h.Visibility,
        TrustState = h.TrustState, Origin = h.Origin, Enabled = h.Enabled, IsActive = true,
    };

    /// <summary>
    /// An integration's id, name, slug and ownership columns as an unattached row (no configuration, no
    /// credentials): enough for a visibility decision and for the gate.
    /// </summary>
    public static IQueryable<IntegrationHead> IntegrationHeads(IQueryable<IntegrationEntity> q) =>
        q.Select(i => new IntegrationHead(i.IntegrationId, i.Name, i.Slug, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled));

    /// <summary>
    /// An integration reference resolved as the integration_action step resolves it: among these rows (the
    /// ones that count), slug first, then name, one invariant comparison; two at the same step are ambiguous.
    /// </summary>
    public static (IntegrationHead? Head, bool Ambiguous) MatchIntegrationReference(IReadOnlyList<IntegrationHead> heads, string reference)
    {
        var bySlug = heads.Where(i => string.Equals(i.Slug, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = bySlug.Count > 0 ? bySlug : heads.Where(i => string.Equals(i.Name, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count > 1 ? (null, true) : (matches.FirstOrDefault(), false);
    }

    public sealed record IntegrationHead(Guid IntegrationId, string Name, string Slug, Guid? OwnerUserId, string Visibility,
        string TrustState, string Origin, bool Enabled)
    {
        public IntegrationEntity ToIntegration() => new()
        {
            IntegrationId = IntegrationId, Name = Name, Slug = Slug, OwnerUserId = OwnerUserId, Visibility = Visibility,
            TrustState = TrustState, Origin = Origin, Enabled = Enabled, IsActive = true,
        };
    }

    /// <summary>The answer for an ambiguous reference: it names only what the caller gave.</summary>
    public static string AmbiguousMcpServer(string reference) =>
        $"MCP server reference '{reference}' is ambiguous: more than one visible MCP server matches";

    public static string AmbiguousIntegration(string reference) =>
        $"integration reference '{reference}' is ambiguous: more than one visible integration matches";

    public const string AmbiguousCode = "ambiguous_reference";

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
        var integration = await OwnershipAsync(db, id, ct);
        return integration is null || !integration.IsActive || Hidden(integration, user);
    }

    // Only the columns a visibility decision needs (never the configuration or the credentials).
    private sealed record Ownership(bool IsActive, string Origin, Guid? OwnerUserId, string Visibility);

    private static Task<Ownership?> OwnershipAsync(Data.Db.AppDbContext db, Guid integrationId, CancellationToken ct) =>
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.Integrations.Where(i => i.IntegrationId == integrationId)
                .Select(i => new Ownership(i.IsActive, i.Origin, i.OwnerUserId, i.Visibility)), ct);

    private static bool Hidden(Ownership o, ICurrentUser user) =>
        o.Origin == ConnectionOrigin.Hub
        && !(user.IsAuthenticated && (o.Visibility == ConnectionVisibility.Shared
                                      || (ConnectionAccess.OwnerIdentity(user) is { } me && o.OwnerUserId == me)));

    /// <summary>
    /// Whether this integration id names someone else's owner-only hub integration (active or not). A row
    /// that does not exist is not hidden: the caller decides what a missing one means.
    /// </summary>
    public static async Task<bool> IntegrationHiddenFromAsync(this Data.Db.AppDbContext db, Guid integrationId, ICurrentUser user, CancellationToken ct)
    {
        var integration = await OwnershipAsync(db, integrationId, ct);
        return integration is not null && Hidden(integration, user);
    }

    /// <summary>Whether this MCP server id names someone else's owner-only hub server (decided from its ownership columns only).</summary>
    public static async Task<bool> McpServerHiddenFromAsync(this Data.Db.AppDbContext db, Guid serverId, ICurrentUser user, CancellationToken ct)
    {
        var server = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.McpServers.Where(s => s.McpServerId == serverId)
                .Select(s => new Ownership(s.IsActive, s.Origin, s.OwnerUserId, s.Visibility)), ct);
        return server is not null && Hidden(server, user);
    }

    public static bool HiddenFrom(this IntegrationEntity i, ICurrentUser user) =>
        i.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled), user);
}

/// <summary>
/// The connection a call was allowed to use is no longer there for its caller when its credentials or tokens
/// are read: deleted, deactivated, hidden from the caller, or no longer linked to the credential. Thrown
/// before anything about the credential is read and before anything is sent; every caller answers it exactly
/// as it answers a connection that does not exist. Its text is never shown to anyone.
/// </summary>
public sealed class ConnectionGoneException() : Exception("the connection is not available");
