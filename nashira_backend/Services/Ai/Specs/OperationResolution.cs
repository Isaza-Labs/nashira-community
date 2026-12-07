using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Specs;

/// <summary>
/// The one answer to "which operation does this id name, for this caller". Every place that turns an
/// operation id into an operation (the gate, the executor, the deny rows, the read-only check, skills,
/// operation details) asks it, so they cannot disagree.
///
/// With a source, it is that source's operation. Without one, among the specs that define the id, the
/// ones the caller may see win, first by API name (ordinal) - a stable order that does not depend on
/// how the rows were stored. A hub spec the caller may not see is as absent: it never shadows a spec
/// they can see, and it is returned only when <c>includeHidden</c> is set and nothing visible defines
/// the id (the gate's case: it records the refusal and answers as for a missing operation).
///
/// The index can be stale; the database decides. A spec whose row is gone or inactive, or whose
/// integration row is gone or inactive, is absent for everyone, whatever the index still holds. API
/// names are compared exactly (ordinal) here, in every set below and wherever an API is selected (a
/// source, the index, the deny rows, the listings): two specs whose names differ only by case are two
/// APIs, ordered deterministically.
/// </summary>
public static class OperationResolution
{
    public static async Task<ApiOperation?> ResolveAsync(AppDbContext db, IApiSpecIndex specs, ICurrentUser? user,
        string operationId, string? source, bool includeHidden, CancellationToken ct) =>
        await PickAsync(db, specs, user, o => string.Equals(o.OperationId, operationId, StringComparison.Ordinal), source, includeHidden, ct);

    /// <summary>The same choice among operations whose ids equal this one once folded.</summary>
    public static async Task<ApiOperation?> ResolveFoldedAsync(AppDbContext db, IApiSpecIndex specs, ICurrentUser? user,
        string operationId, string? source, bool includeHidden, CancellationToken ct)
    {
        var folded = YamlSpecIndex.FoldOperationId(operationId);
        return await PickAsync(db, specs, user, o => YamlSpecIndex.FoldOperationId(o.OperationId) == folded, source, includeHidden, ct);
    }

    private static async Task<ApiOperation?> PickAsync(AppDbContext db, IApiSpecIndex specs, ICurrentUser? user,
        Func<ApiOperation, bool> matches, string? source, bool includeHidden, CancellationToken ct)
    {
        await specs.EnsureLoadedAsync(ct);
        var candidates = specs.All()
            .Where(o => matches(o) && (string.IsNullOrWhiteSpace(source) || string.Equals(o.Api, source, StringComparison.Ordinal)))
            .OrderBy(o => o.Api, StringComparer.Ordinal)
            .ToList();
        if (candidates.Count == 0) return null;
        var (absent, hidden) = await ClassifyAsync(db, user, candidates.Select(c => c.Api).Distinct(StringComparer.Ordinal).ToList(), ct);
        var present = candidates.Where(c => !absent.Contains(c.Api)).ToList();
        return present.FirstOrDefault(c => !hidden.Contains(c.Api)) ?? (includeHidden ? present.FirstOrDefault() : null);
    }

    /// <summary>
    /// The APIs among these that the caller must not be shown: absent ones (no active spec row, or an
    /// integration row gone or inactive) and hidden ones (a hub integration the caller may not see).
    /// Legacy and unbound active specs are seen as before. No caller sees no hub integration.
    /// </summary>
    public static async Task<HashSet<string>> HiddenApisAsync(AppDbContext db, ICurrentUser? user, IReadOnlyCollection<string> apis,
        CancellationToken ct)
    {
        var (absent, hidden) = await ClassifyAsync(db, user, apis, ct);
        absent.UnionWith(hidden);
        return absent;
    }

    private static async Task<(HashSet<string> Absent, HashSet<string> Hidden)> ClassifyAsync(AppDbContext db, ICurrentUser? user,
        IReadOnlyCollection<string> apis, CancellationToken ct)
    {
        var absent = new HashSet<string>(apis, StringComparer.Ordinal);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (apis.Count == 0) return (absent, hidden);
        var specs = await db.AiApiSpecs.AsNoTracking()
            .Where(s => apis.Contains(s.Api) && s.IsActive)
            .Select(s => new { s.Api, s.IntegrationId })
            .ToListAsync(ct);
        var ids = specs.Where(s => s.IntegrationId != null).Select(s => s.IntegrationId!.Value).Distinct().ToList();
        var integrations = await db.Integrations.AsNoTracking()
            .Where(i => ids.Contains(i.IntegrationId))
            .Select(i => new { i.IntegrationId, i.IsActive, i.Origin, i.OwnerUserId, i.Visibility })
            .ToDictionaryAsync(i => i.IntegrationId, ct);
        foreach (var s in specs)
        {
            // Only an exact name is this API.
            if (!absent.Contains(s.Api)) continue;
            if (s.IntegrationId is { } id)
            {
                // Its integration is gone or inactive: the spec is gone with it, for everyone.
                if (!integrations.TryGetValue(id, out var i) || !i.IsActive) continue;
                var connection = new ConnectionRef(ConnectionKind.Api, id, string.Empty, i.OwnerUserId, i.Visibility, string.Empty, i.Origin, true);
                if (i.Origin == ConnectionOrigin.Hub && (user is null || !ConnectionAccess.CanSee(connection, user))) hidden.Add(s.Api);
            }
            absent.Remove(s.Api);
        }
        return (absent, hidden);
    }
}
