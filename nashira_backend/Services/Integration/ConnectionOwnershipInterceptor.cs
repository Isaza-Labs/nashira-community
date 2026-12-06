using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Integration;

// Fills the Hybrid P0 ownership columns on NEW mcp_servers / integrations / ai_api_specs rows;
// existing rows are never changed here. Hybrid P1: an mcp_servers or integrations row whose Origin
// is not exactly a known value (null included) is refused on insert and on update.
//
// OwnerUserId: copied from CreatedBy when not set. Metadata only, nothing reads it, and it keeps
// new rows consistent with the migration's backfill.
//
// Visibility:
//   - Integrations:Hub off: nothing is changed; the entity default "shared" (today's behaviour)
//     or whatever the code set stands.
//   - Hub on: the owner_only default applies only when nobody chose a visibility
//     (VisibilityIsExplicit is false) AND the row has an owner. An explicit choice, "shared"
//     included, is kept. A row with no owner (a seeded built-in spec, or anything created with
//     no signed-in user) stays "shared": owner_only with no owner is a row nobody could ever see
//     or use once P2 enforces visibility.
//   - Always (fail closed): a new row whose visibility is not a known value, or that is
//     owner_only with no owner, is refused with an InvalidOperationException before anything is
//     written. Nothing creates such a row today; the check keeps a later caller from doing so.
public sealed class ConnectionOwnershipInterceptor : SaveChangesInterceptor
{
    private readonly bool _hub;

    public ConnectionOwnershipInterceptor(IntegrationsOptions options) => _hub = options.Hub;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return ValueTask.FromResult(result);
    }

    internal void Apply(DbContext? context)
    {
        if (context is null) return;
        foreach (var entry in context.ChangeTracker.Entries())
        {
            // An origin that is not exactly one of the known values would silently fall back to the
            // unenforced legacy path ("Hub" is not "hub"), so it is refused on insert and on update.
            if (entry.State is EntityState.Added or EntityState.Modified && entry.Entity is McpServer or Data.Models.Integration)
            {
                var origin = entry.Entity is McpServer m ? m.Origin : ((Data.Models.Integration)entry.Entity).Origin;
                if (origin is null || !ConnectionOrigin.All.Contains(origin, StringComparer.Ordinal))
                    throw new InvalidOperationException(
                        $"refusing to save a {entry.Metadata.ClrType.Name} with an unknown origin");
            }

            if (entry.State != EntityState.Added || entry.Entity is not IOwnedConnection row) continue;

            row.OwnerUserId ??= row.CreatedBy;

            if (_hub && !row.VisibilityIsExplicit && row.OwnerUserId is not null)
                row.Visibility = ConnectionVisibility.OwnerOnly;

            if (!ConnectionVisibility.All.Contains(row.Visibility, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"refusing to create a {entry.Metadata.ClrType.Name} with an unknown visibility");
            if (row.Visibility == ConnectionVisibility.OwnerOnly && row.OwnerUserId is null)
                throw new InvalidOperationException(
                    $"refusing to create an owner_only {entry.Metadata.ClrType.Name} with no owner");
        }
    }
}
