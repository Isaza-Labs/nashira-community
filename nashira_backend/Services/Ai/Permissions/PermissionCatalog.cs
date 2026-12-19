using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;

namespace nashira_backend.Services.Ai.Permissions;

// One grantable thing: a capability domain, or a specific external system.
//
// `Key` is what lands in UserToolPermission.ToolDomain. Resource keys are prefixed
// (`mcp:Splunk`, `api:netbox`, `integration:netbox-lab`) so they cannot collide with a
// capability domain, and so the kind is readable straight off the stored row.
public sealed record PermissionResource(string Key, string Kind, string Label, string? Description);

public interface IPermissionCatalog
{
    /// <summary>What the caller may grant on: capability domains and the systems the caller can see.</summary>
    Task<IReadOnlyList<PermissionResource>> ListAsync(CancellationToken ct);

    /// <summary>Whether the key names something the caller may grant on (a hidden target is an unknown one).</summary>
    Task<bool> ExistsAsync(string key, CancellationToken ct);

    /// <summary>
    /// A test for stored rows: true when the key names a target the caller cannot see (someone else's owner-only
    /// connection or a spec bound to one) and is not spelled exactly as a live target the caller can see. Such rows are
    /// left out of what the caller reads and are never changed by the caller's writes; they stay in force, since
    /// the guard decides for the acting user, not for the admin reading them.
    /// </summary>
    Task<Func<string, bool>> HiddenTargetTestAsync(CancellationToken ct);
}

// The set of things a permission can be granted on, built from what is actually
// registered rather than from a list in the source.
//
// The old catalogue was a hardcoded `["awx", "netbox", "infoblox", "servicenow", …]`
// that named four vendors this installation may never have heard of, did not name the
// domains the tools actually carry, and could not name the NetBox that was registered
// yesterday. Granting "netbox" meant nothing to the agent and everything to the admin
// reading the screen.
public sealed class PermissionCatalog : IPermissionCatalog
{
    public const string KindDomain = "domain";
    public const string KindIntegration = "integration";
    public const string KindMcp = "mcp";
    public const string KindApi = "api";

    public const string IntegrationPrefix = "integration:";
    public const string McpPrefix = "mcp:";
    public const string ApiPrefix = "api:";

    private readonly AppDbContext _db;
    private readonly Identity.ICurrentUser _user;

    public PermissionCatalog(AppDbContext db, Identity.ICurrentUser user)
    {
        _db = db;
        _user = user;
    }

    // Capability domains come from the tool matrix itself, so a tool added tomorrow
    // brings its domain with it instead of needing a second list updated by hand.
    public static IReadOnlyList<PermissionResource> Domains() =>
        PermissionClassifier.Matrix.Values
            .Select(p => p.Domain)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .Select(d => new PermissionResource(d, KindDomain, d, $"Every {d} tool"))
            .ToList();

    public async Task<IReadOnlyList<PermissionResource>> ListAsync(CancellationToken ct) =>
        (await ListAllAsync(includeDeleted: false, ct)).Where(r => !r.Hidden).Select(r => r.Resource).ToList();

    public async Task<Func<string, bool>> HiddenTargetTestAsync(CancellationToken ct)
    {
        // Deleted hidden targets count too: a stored row on someone else's deleted owner-only connection (or a spec
        // of one) names it as much as before the delete. A deleted visible target vouches for nothing: its exact
        // spelling does not unmask a row that names a live (or deleted) hidden target spelled the same way.
        var all = await ListAllAsync(includeDeleted: true, ct);
        var visible = all.Where(r => r.IsActive && !r.Hidden).Select(r => r.Resource.Key).ToList();
        var hidden = all.Where(r => r.Hidden).Select(r => r.Resource.Key).ToList();
        // A key that names a hidden target is shown only when it is spelled exactly as a target the caller can
        // see (names are unique per audience, so the same exact name may be someone's private server and a shared
        // one). Matching a visible target only without regard to case is not enough: MCP names keep their case and
        // are unique per audience by exact spelling, so someone's owner-only "Splunk" and a shared "splunk" are two
        // servers, and a row stored as "mcp:Splunk" is the hidden one's. A key that is a case variant of both, and
        // exactly neither, is hidden too: it cannot be told apart, so it is neither shown nor changed (fail closed).
        return key => hidden.Any(h => SameTarget(h, key)) && !visible.Any(v => SameSpelling(v, key));
    }

    /// <summary>
    /// Whether two keys are spelled the same: the kind prefix without regard to case, the rest exactly. Stricter
    /// than <see cref="SameTarget"/>, which is the guard's rule for which rows apply to a target.
    /// </summary>
    public static bool SameSpelling(string a, string b)
    {
        static (string Prefix, string Name) Split(string key)
        {
            foreach (var prefix in new[] { IntegrationPrefix, McpPrefix, ApiPrefix })
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return (prefix, key[prefix.Length..]);
            return (string.Empty, key);
        }
        var (pa, ra) = Split(a);
        var (pb, rb) = Split(b);
        return pa == pb && string.Equals(ra, rb, StringComparison.Ordinal);
    }

    /// <summary>
    /// The key a write stores for a requested target: always a visible target's own key, the one spelled as requested
    /// when there is one (with the kind prefix as the catalog writes it: "MCP:splunk" is stored as "mcp:splunk"), else
    /// the lowest by ordinal. A row is never stored under a spelling the caller cannot
    /// see (say "mcp:Splunk" typed for a shared "splunk" while someone's private "Splunk" exists): such a row would
    /// be hidden from the caller as soon as it is written, and the answer would tell them it is someone else's.
    /// Null when the key names nothing in <paramref name="visible"/>.
    /// </summary>
    public static string? StoredKey(IEnumerable<PermissionResource> visible, string requested)
    {
        var matches = visible.Where(r => SameTarget(r.Key, requested)).Select(r => r.Key).ToList();
        if (matches.Count == 0) return null;
        return matches.FirstOrDefault(k => SameSpelling(k, requested))
            ?? matches.OrderBy(k => k, StringComparer.Ordinal).First();
    }

    /// <summary>
    /// The rows of one user's set that a write on <paramref name="domain"/> replaces or removes: every row that names
    /// the target by the guard's rule (older rows may differ only by case), except a row on a target hidden from the
    /// caller, which a write never touches. The row spelled exactly as <paramref name="domain"/> comes first, then by id.
    /// </summary>
    public static List<Data.Models.UserToolPermission> RowsForWrite(
        IEnumerable<Data.Models.UserToolPermission> existing, string domain, Func<string, bool> hidden) =>
        existing.Where(p => SameTarget(p.ToolDomain, domain) && !hidden(p.ToolDomain))
            .OrderBy(p => string.Equals(p.ToolDomain, domain, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(p => p.UserToolPermissionId)
            .ToList();

    // Every live target (or every target, deleted ones included), each marked hidden when the caller may not
    // see it, and active unless it was deleted.
    private async Task<List<(PermissionResource Resource, bool Hidden, bool IsActive)>> ListAllAsync(bool includeDeleted, CancellationToken ct)
    {
        var result = Domains().Select(d => (d, false, true)).ToList();
        var signedIn = _user.IsAuthenticated;
        var callerId = signedIn ? _user.UserId : Guid.Empty;
        static bool HiddenRow(string origin, string visibility, Guid? owner, bool signedIn, Guid callerId) =>
            origin == Data.Models.ConnectionOrigin.Hub
            && !(signedIn && (visibility == Data.Models.ConnectionVisibility.Shared || owner == callerId));

        var integrations = await _db.Integrations.AsNoTracking()
            .Where(i => includeDeleted || i.IsActive)
            .OrderBy(i => i.Name)
            .Select(i => new { i.IntegrationId, i.Name, i.Slug, i.Type, i.Origin, i.Visibility, i.OwnerUserId, i.IsActive })
            .ToListAsync(ct);
        result.AddRange(integrations.Select(i => (new PermissionResource(
            IntegrationPrefix + i.Slug, KindIntegration, i.Name,
            string.IsNullOrWhiteSpace(i.Type) ? "Integration" : $"{i.Type} integration"),
            HiddenRow(i.Origin, i.Visibility, i.OwnerUserId, signedIn, callerId), i.IsActive)));

        var mcpServers = await _db.McpServers.AsNoTracking()
            .Where(s => includeDeleted || s.IsActive)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Name, s.ToolCount, s.Origin, s.Visibility, s.OwnerUserId, s.IsActive })
            .ToListAsync(ct);
        result.AddRange(mcpServers.Select(s => (new PermissionResource(
            McpPrefix + s.Name, KindMcp, s.Name, $"MCP server · {s.ToolCount} tools"),
            HiddenRow(s.Origin, s.Visibility, s.OwnerUserId, signedIn, callerId), s.IsActive)));

        // A spec bound to an integration the caller cannot see is hidden with it (an inactive owner is
        // not hidden: its spec is listed as before).
        var hiddenOwners = await _db.Integrations.AsNoTracking()
            .Select(i => new { i.IntegrationId, i.Origin, i.Visibility, i.OwnerUserId })
            .ToListAsync(ct);
        var hiddenOwnerIds = hiddenOwners.Where(i => HiddenRow(i.Origin, i.Visibility, i.OwnerUserId, signedIn, callerId))
            .Select(i => i.IntegrationId).ToHashSet();
        var specs = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => includeDeleted || s.IsActive)
            .OrderBy(s => s.Api)
            .Select(s => new { s.Api, s.OperationCount, s.IntegrationId, s.IsActive })
            .ToListAsync(ct);
        result.AddRange(specs.Select(s => (new PermissionResource(
            ApiPrefix + s.Api, KindApi, s.Api, $"API spec · {s.OperationCount} operations"),
            s.IntegrationId is { } owner && hiddenOwnerIds.Contains(owner), s.IsActive)));

        return result;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        var k = (key ?? string.Empty).Trim();
        if (k.Length == 0) return false;
        var all = await ListAsync(ct);
        return all.Any(r => SameTarget(r.Key, k));
    }

    /// <summary>
    /// Whether two permission keys name the same target. An API is its exact name: two APIs whose names
    /// differ only by case are two targets, each with its own row. Other keys (an MCP server's name, an
    /// integration's slug, a capability domain) are written by hand in different screens and match
    /// without regard to case. Used for validation, for updates and by the guard.
    /// </summary>
    public static bool SameTarget(string a, string b)
    {
        var aApi = a.StartsWith(ApiPrefix, StringComparison.OrdinalIgnoreCase);
        var bApi = b.StartsWith(ApiPrefix, StringComparison.OrdinalIgnoreCase);
        if (aApi || bApi)
            return aApi && bApi && string.Equals(a[ApiPrefix.Length..], b[ApiPrefix.Length..], StringComparison.Ordinal);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
