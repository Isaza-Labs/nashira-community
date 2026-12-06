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

    // Fix round 1 (Gemini SF-5): the migration's SQL, generated offline on the Npgsql provider
    // (no database). It has never been run against Postgres in this environment; this at least
    // proves both directions generate and say what they should.
    [Fact]
    public void Phase23_up_and_down_generate_the_expected_sql()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();
        const string phase22 = "20261127212802_Phase22_PythonModuleInstallTargets";
        const string phase23 = "20261206030000_Phase23_HybridP0";

        var up = migrator.GenerateScript(fromMigration: phase22, toMigration: phase23);
        foreach (var table in new[] { "mcp_servers", "integrations", "ai_api_specs" })
        {
            Assert.Contains($"ALTER TABLE {table} ADD \"OwnerUserId\" uuid", up);
            Assert.Contains($"ALTER TABLE {table} ADD \"Visibility\" text NOT NULL DEFAULT 'shared'", up);
            Assert.Contains($"ALTER TABLE {table} ADD \"TrustState\" text NOT NULL DEFAULT 'custom'", up);
            Assert.Contains($"UPDATE {table} SET \"OwnerUserId\" = \"CreatedBy\" WHERE \"OwnerUserId\" IS NULL;", up);
        }
        Assert.Contains("ALTER TABLE ai_api_specs ADD \"AllowPrivateNetworkExplicit\" boolean NOT NULL DEFAULT FALSE", up);
        // Nothing else is touched: no existing column is altered or dropped going up.
        Assert.DoesNotContain("DROP COLUMN", up);
        Assert.DoesNotContain("ALTER COLUMN", up);

        var down = migrator.GenerateScript(fromMigration: phase23, toMigration: phase22);
        foreach (var table in new[] { "mcp_servers", "integrations", "ai_api_specs" })
            foreach (var column in new[] { "OwnerUserId", "Visibility", "TrustState" })
                Assert.Contains($"ALTER TABLE {table} DROP COLUMN \"{column}\"", down);
        Assert.Contains("ALTER TABLE ai_api_specs DROP COLUMN \"AllowPrivateNetworkExplicit\"", down);
    }
}
