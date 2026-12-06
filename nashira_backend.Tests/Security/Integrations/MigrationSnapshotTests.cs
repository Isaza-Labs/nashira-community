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

    private const string Phase23 = "20261206030000_Phase23_HybridP0";
    private const string Phase24 = "20261206203849_Phase24_HybridP1Enforcement";
    private const string Phase25 = "20261206230903_Phase25_HybridP1AdminBaseline";

    [Fact]
    public void The_model_has_no_changes_pending_against_the_snapshot()
    {
        using var db = NpgsqlContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Phase25_is_the_latest_migration_and_follows_Phase24_and_Phase23()
    {
        using var db = NpgsqlContext();
        var migrations = db.GetService<IMigrationsAssembly>().Migrations.Keys.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Phase25, migrations[^1]);
        Assert.Equal(Phase24, migrations[^2]);
        Assert.Equal(Phase23, migrations[^3]);
    }

    [Fact]
    public void Phase25_adds_and_drops_only_the_admin_baseline_column()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(fromMigration: Phase24, toMigration: Phase25);
        Assert.Contains("ALTER TABLE tool_policies ADD \"AdminBaselineTier\" text;", up);
        Assert.DoesNotContain("DROP ", up);
        var down = migrator.GenerateScript(fromMigration: Phase25, toMigration: Phase24);
        Assert.Contains("ALTER TABLE tool_policies DROP COLUMN \"AdminBaselineTier\";", down);
    }

    // The migration's SQL, generated offline on the Npgsql provider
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

    // Hybrid P1: the enforcement tables and the Origin column. Generated offline, like Phase23's.
    [Fact]
    public void Phase24_up_and_down_generate_the_expected_sql()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();

        var up = migrator.GenerateScript(fromMigration: Phase23, toMigration: Phase24);
        foreach (var table in new[] { "mcp_servers", "integrations" })
            Assert.Contains($"ALTER TABLE {table} ADD \"Origin\" text NOT NULL DEFAULT 'legacy'", up);
        foreach (var table in new[] { "tool_manifests", "tool_manifest_entries", "tool_policies", "tool_grants", "call_approvals" })
            Assert.Contains($"CREATE TABLE {table} (", up);
        Assert.Contains("CONSTRAINT \"PK_tool_policies\" PRIMARY KEY (\"ConnectionKind\", \"ConnectionId\", \"ToolName\")", up);
        Assert.Contains("CONSTRAINT \"PK_tool_manifest_entries\" PRIMARY KEY (\"ToolManifestId\", \"ToolName\")", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_tool_manifests_one_active\" ON tool_manifests (\"ConnectionKind\", \"ConnectionId\") WHERE \"Status\" = 'active';", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_tool_grants_one_live_per_user\" ON tool_grants (\"ConnectionKind\", \"ConnectionId\", \"ToolName\", \"PrincipalUserId\") WHERE \"RevokedAt\" IS NULL AND \"PrincipalUserId\" IS NOT NULL;", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_tool_grants_one_live_shared\" ON tool_grants (\"ConnectionKind\", \"ConnectionId\", \"ToolName\") WHERE \"RevokedAt\" IS NULL AND \"PrincipalUserId\" IS NULL;", up);
        // The schema text and hints are text, not jsonb: jsonb would reorder keys under the stored hash.
        Assert.Contains("\"InputSchemaJson\" text NOT NULL", up);
        Assert.DoesNotContain("jsonb", up);
        // Nothing existing is altered or dropped going up.
        Assert.DoesNotContain("DROP ", up);
        Assert.DoesNotContain("ALTER COLUMN", up);

        var down = migrator.GenerateScript(fromMigration: Phase24, toMigration: Phase23);
        foreach (var table in new[] { "tool_manifest_entries", "tool_manifests", "tool_policies", "tool_grants", "call_approvals" })
            Assert.Contains($"DROP TABLE {table};", down);
        foreach (var table in new[] { "mcp_servers", "integrations" })
            Assert.Contains($"ALTER TABLE {table} DROP COLUMN \"Origin\"", down);
    }

    // No behaviour yet: a connection created without saying where it came from is legacy.
    [Fact]
    public void A_new_connection_row_is_legacy_unless_it_says_otherwise()
    {
        Assert.Equal(nashira_backend.Data.Models.ConnectionOrigin.Legacy, new nashira_backend.Data.Models.McpServer().Origin);
        Assert.Equal(nashira_backend.Data.Models.ConnectionOrigin.Legacy, new nashira_backend.Data.Models.Integration().Origin);
    }
}
