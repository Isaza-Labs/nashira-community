using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Integration;

// Fills the Hybrid P0 ownership columns on NEW mcp_servers / integrations / ai_api_specs rows.
//
// OwnerUserId is copied from CreatedBy when it is not set: metadata only, nothing reads it, and
// it keeps new rows consistent with the migration's backfill. Visibility becomes owner_only
// only when Integrations:Hub is on; with the flag off the entity default ("shared", today's
// behaviour) stands. Existing rows are never touched here.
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
            if (entry.State != EntityState.Added) continue;
            switch (entry.Entity)
            {
                case McpServer m:
                    m.OwnerUserId ??= m.CreatedBy;
                    if (_hub) m.Visibility = ConnectionVisibility.OwnerOnly;
                    break;
                case Data.Models.Integration i:
                    i.OwnerUserId ??= i.CreatedBy;
                    if (_hub) i.Visibility = ConnectionVisibility.OwnerOnly;
                    break;
                case AiApiSpec s:
                    s.OwnerUserId ??= s.CreatedBy;
                    if (_hub) s.Visibility = ConnectionVisibility.OwnerOnly;
                    break;
            }
        }
    }
}
