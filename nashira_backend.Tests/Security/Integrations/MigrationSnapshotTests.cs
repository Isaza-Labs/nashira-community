using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using nashira_backend.Data.Db;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: the Phase23 snapshot and Designer were written by hand (the offline build has no
// dotnet-ef). EF refuses to migrate at boot when the model and the latest snapshot differ, so the
// model is compared with the snapshot here, on the Npgsql provider, without a database.
public class MigrationSnapshotTests
{
    private static AppDbContext NpgsqlContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=unused.invalid;Database=unused").Options);

    [Fact]
    public void The_model_has_no_changes_pending_against_the_snapshot()
    {
        using var db = NpgsqlContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Phase23_is_the_latest_migration()
    {
        using var db = NpgsqlContext();
        var migrations = db.GetService<IMigrationsAssembly>().Migrations.Keys.Order(StringComparer.Ordinal).ToList();
        Assert.Equal("20261206030000_Phase23_HybridP0", migrations[^1]);
    }
}
