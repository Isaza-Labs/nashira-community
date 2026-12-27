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
    private const string Phase26 = "20261209090000_Phase26_HybridP1ConnectionUniqueness";
    private const string Phase27 = "20261226120000_Phase27_BuiltinSkillOverrides";
    private const string Phase28 = "20261226150000_Phase28_GitRepositoryPrivateNetwork";

    [Fact]
    public void The_model_has_no_changes_pending_against_the_snapshot()
    {
        using var db = NpgsqlContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Phase28_is_the_latest_migration_and_follows_Phase27_Phase26_Phase25_Phase24_and_Phase23()
    {
        using var db = NpgsqlContext();
        var migrations = db.GetService<IMigrationsAssembly>().Migrations.Keys.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Phase28, migrations[^1]);
        Assert.Equal(Phase27, migrations[^2]);
        Assert.Equal(Phase26, migrations[^3]);
        Assert.Equal(Phase25, migrations[^4]);
        Assert.Equal(Phase24, migrations[^5]);
        Assert.Equal(Phase23, migrations[^6]);
    }

    // Git repositories get the private-network opt-in: one column, false for existing rows, nothing else
    // touched, and going down drops only that column.
    [Fact]
    public void Phase28_adds_and_drops_only_the_git_repository_private_network_column()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(fromMigration: Phase27, toMigration: Phase28);
        Assert.Contains("ALTER TABLE git_repositories ADD \"AllowPrivateNetwork\" boolean NOT NULL DEFAULT FALSE;", up);
        Assert.Equal(1, up.Split("ALTER TABLE").Length - 1);
        Assert.DoesNotContain("CREATE ", up);
        Assert.DoesNotContain("DROP ", up);
        var down = migrator.GenerateScript(fromMigration: Phase28, toMigration: Phase27);
        Assert.Contains("ALTER TABLE git_repositories DROP COLUMN \"AllowPrivateNetwork\";", down);
        Assert.Equal(1, down.Split("ALTER TABLE").Length - 1);
    }

    // Built-in skill edits move into the database: one new table with a unique name, nothing
    // else touched, and going down drops only that table.
    [Fact]
    public void Phase27_creates_and_drops_only_the_builtin_skill_overrides_table()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(fromMigration: Phase26, toMigration: Phase27);
        Assert.Contains("CREATE TABLE builtin_skill_overrides (", up);
        Assert.Contains("\"BuiltinSkillOverrideId\" uuid NOT NULL", up);
        Assert.Contains("\"Name\" text NOT NULL", up);
        Assert.Contains("\"Content\" text NOT NULL", up);
        Assert.Contains("\"Revision\" uuid NOT NULL", up);
        Assert.Contains("\"UpdatedBy\" uuid,", up);
        Assert.Contains("\"CreatedAt\" timestamp with time zone NOT NULL", up);
        Assert.Contains("\"UpdatedAt\" timestamp with time zone NOT NULL", up);
        Assert.Contains("CONSTRAINT \"PK_builtin_skill_overrides\" PRIMARY KEY (\"BuiltinSkillOverrideId\")", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_builtin_skill_overrides_Name\" ON builtin_skill_overrides (\"Name\");", up);
        Assert.Equal(1, up.Split("CREATE TABLE").Length - 1);
        Assert.DoesNotContain("ALTER TABLE", up);
        Assert.DoesNotContain("DROP ", up);
        var down = migrator.GenerateScript(fromMigration: Phase27, toMigration: Phase26);
        Assert.Contains("DROP TABLE builtin_skill_overrides;", down);
        Assert.Equal(1, down.Split("DROP TABLE").Length - 1);
        Assert.DoesNotContain("ALTER TABLE", down);
    }

    // Connection names and slugs become unique per audience: the three old indexes are replaced, nothing
    // else is touched, and going down restores them.
    [Fact]
    public void Phase26_replaces_only_the_connection_name_and_slug_indexes()
    {
        using var db = NpgsqlContext();
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(fromMigration: Phase25, toMigration: Phase26);
        const string own = "\"Origin\" = 'hub' AND \"Visibility\" = 'owner_only'";
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_Name\" ON integrations (\"Name\") WHERE \"IsActive\" AND NOT (" + own + ");", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_OwnerUserId_Name\" ON integrations (\"OwnerUserId\", \"Name\") WHERE \"IsActive\" AND " + own + ";", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_Slug\" ON integrations (\"Slug\") WHERE NOT (" + own + ");", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_OwnerUserId_Slug\" ON integrations (\"OwnerUserId\", \"Slug\") WHERE " + own + ";", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_mcp_servers_Name\" ON mcp_servers (\"Name\") WHERE \"IsActive\" AND NOT (" + own + ");", up);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_mcp_servers_OwnerUserId_Name\" ON mcp_servers (\"OwnerUserId\", \"Name\") WHERE \"IsActive\" AND " + own + ";", up);
        Assert.Equal(3, up.Split("DROP INDEX").Length - 1);
        // A live owner-only hub row has an owner: rows without one are deactivated first, then the check.
        const string check = "CHECK (NOT (\"IsActive\" AND " + own + " AND \"OwnerUserId\" IS NULL))";
        foreach (var table in new[] { "integrations", "mcp_servers" })
        {
            Assert.Contains("UPDATE " + table + " SET \"IsActive\" = false WHERE \"IsActive\" AND " + own + " AND \"OwnerUserId\" IS NULL;", up);
            Assert.Contains("ALTER TABLE " + table + " ADD CONSTRAINT \"CK_" + table + "_owner_only_has_owner\" " + check + ";", up);
        }
        Assert.True(up.IndexOf("UPDATE integrations", StringComparison.Ordinal) < up.IndexOf("ADD CONSTRAINT", StringComparison.Ordinal));
        Assert.Equal(2, up.Split("ALTER TABLE").Length - 1);
        var down = migrator.GenerateScript(fromMigration: Phase26, toMigration: Phase25);
        Assert.Contains("ALTER TABLE integrations DROP CONSTRAINT \"CK_integrations_owner_only_has_owner\";", down);
        Assert.Contains("ALTER TABLE mcp_servers DROP CONSTRAINT \"CK_mcp_servers_owner_only_has_owner\";", down);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_Slug\" ON integrations (\"Slug\");", down);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_integrations_Name\" ON integrations (\"Name\") WHERE \"IsActive\";", down);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_mcp_servers_Name\" ON mcp_servers (\"Name\") WHERE \"IsActive\";", down);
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
