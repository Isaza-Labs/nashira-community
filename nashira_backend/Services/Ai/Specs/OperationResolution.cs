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
            .Where(o => matches(o) && (string.IsNullOrWhiteSpace(source) || string.Equals(o.Api, source, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(o => o.Api, StringComparer.Ordinal)
            .ToList();
        if (candidates.Count == 0) return null;
        var hidden = await HiddenApisAsync(db, user, candidates.Select(c => c.Api).Distinct().ToList(), ct);
        return candidates.FirstOrDefault(c => !hidden.Contains(c.Api)) ?? (includeHidden ? candidates[0] : null);
    }

    /// <summary>
    /// The APIs among these whose spec belongs to a hub integration the caller may not see. Legacy and
    /// unbound specs are seen as before. No caller sees no hub integration.
    /// </summary>
    public static async Task<HashSet<string>> HiddenApisAsync(AppDbContext db, ICurrentUser? user, IReadOnlyCollection<string> apis,
        CancellationToken ct)
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (apis.Count == 0) return hidden;
        var rows = await db.AiApiSpecs.AsNoTracking()
            .Where(s => apis.Contains(s.Api) && s.IsActive && s.IntegrationId != null)
            .Join(db.Integrations.AsNoTracking(), s => s.IntegrationId!.Value, i => i.IntegrationId,
                (s, i) => new { s.Api, i.Origin, i.OwnerUserId, i.Visibility })
            .ToListAsync(ct);
        foreach (var r in rows)
        {
            if (r.Origin != ConnectionOrigin.Hub) continue;
            var connection = new ConnectionRef(ConnectionKind.Api, Guid.Empty, string.Empty, r.OwnerUserId, r.Visibility, string.Empty, r.Origin, true);
            if (user is null || !ConnectionAccess.CanSee(connection, user)) hidden.Add(r.Api);
        }
        return hidden;
    }
}
