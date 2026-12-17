using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Integration;

// Fills the Hybrid P0 ownership columns on NEW mcp_servers / integrations / ai_api_specs rows;
// existing rows are never changed here. An mcp_servers or integrations row whose Origin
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

            // An existing row may not become owner_only with no owner either (nobody could see it, and the
            // per-owner name and slug indexes treat a missing owner as distinct). A legacy row is checked only
            // when its visibility or owner is what changed, so a legacy save stays as it was.
            if (entry.State == EntityState.Modified && entry.Entity is IOwnedConnection changed
                && changed.Visibility == ConnectionVisibility.OwnerOnly && changed.OwnerUserId is null)
            {
                var hub = entry.Entity is McpServer ms ? ms.Origin == ConnectionOrigin.Hub
                    : entry.Entity is Data.Models.Integration ig && ig.Origin == ConnectionOrigin.Hub;
                if (hub || entry.Property(nameof(IOwnedConnection.OwnerUserId)).IsModified
                        || entry.Property(nameof(IOwnedConnection.Visibility)).IsModified)
                    throw new InvalidOperationException(
                        $"refusing to save an owner_only {entry.Metadata.ClrType.Name} with no owner");
            }

            // A changed visibility must be a known value too (an unknown one would fall outside every
            // visibility rule); a save that leaves it alone is not looked at.
            if (entry.State == EntityState.Modified && entry.Entity is IOwnedConnection visibilityChanged
                && entry.Property(nameof(IOwnedConnection.Visibility)).IsModified
                && !ConnectionVisibility.All.Contains(visibilityChanged.Visibility, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"refusing to save a {entry.Metadata.ClrType.Name} with an unknown visibility");

            if (entry.State != EntityState.Added || entry.Entity is not IOwnedConnection row) continue;

            row.OwnerUserId ??= row.CreatedBy;

            // Only a hub connection gets the owner-only default: visibility is enforced for hub rows alone, so an owner_only
            // label on a legacy row (or on a spec, whose visibility nothing reads) would claim "only me" while everyone
            // sees it, and would suddenly hide it from everyone if its origin were ever changed to hub.
            var isHub = entry.Entity is McpServer hm ? hm.Origin == ConnectionOrigin.Hub
                : entry.Entity is Data.Models.Integration hi && hi.Origin == ConnectionOrigin.Hub;
            if (_hub && isHub && !row.VisibilityIsExplicit && row.OwnerUserId is not null)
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
