using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Hybrid P1: connection names and slugs are unique per audience. Rows everyone can see (legacy, or a
    // hub row shared with everyone) stay unique among themselves; someone's owner-only hub row is unique
    // among that owner's own, so a name or slug held privately never blocks (and so never reveals itself
    // to) anyone else. Every existing row keeps its uniqueness: before this, all of them were unique
    // across both audiences. A live owner-only hub row must have an owner (a check constraint); one without,
    // which nobody could see or use, is deactivated first so the constraint holds for existing data. Going
    // down drops the constraint and does not undo that deactivation.
    public partial class Phase26_HybridP1ConnectionUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A live owner-only hub row with no owner could be seen and used by nobody: it is deactivated, so
            // the check below holds for existing data (nothing anyone sees changes).
            foreach (var table in new[] { "integrations", "mcp_servers" })
                migrationBuilder.Sql(
                    $"UPDATE {table} SET \"IsActive\" = false WHERE \"IsActive\" AND \"Origin\" = 'hub' "
                    + "AND \"Visibility\" = 'owner_only' AND \"OwnerUserId\" IS NULL;");
            migrationBuilder.AddCheckConstraint(name: "CK_integrations_owner_only_has_owner", table: "integrations",
                sql: "NOT (\"IsActive\" AND \"Origin\" = 'hub' AND \"Visibility\" = 'owner_only' AND \"OwnerUserId\" IS NULL)");
            migrationBuilder.AddCheckConstraint(name: "CK_mcp_servers_owner_only_has_owner", table: "mcp_servers",
                sql: "NOT (\"IsActive\" AND \"Origin\" = 'hub' AND \"Visibility\" = 'owner_only' AND \"OwnerUserId\" IS NULL)");

            migrationBuilder.DropIndex(name: "IX_integrations_Name", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_integrations_Slug", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_mcp_servers_Name", table: "mcp_servers");

            migrationBuilder.CreateIndex(name: "IX_integrations_Name", table: "integrations", column: "Name",
                unique: true, filter: "\"IsActive\" AND NOT (\"Origin\" = 'hub' AND \"Visibility\" = 'owner_only')");
            migrationBuilder.CreateIndex(name: "IX_integrations_OwnerUserId_Name", table: "integrations",
                columns: new[] { "OwnerUserId", "Name" }, unique: true, filter: "\"IsActive\" AND \"Origin\" = 'hub' AND \"Visibility\" = 'owner_only'");
            migrationBuilder.CreateIndex(name: "IX_integrations_Slug", table: "integrations", column: "Slug",
                unique: true, filter: "NOT (\"Origin\" = 'hub' AND \"Visibility\" = 'owner_only')");
            migrationBuilder.CreateIndex(name: "IX_integrations_OwnerUserId_Slug", table: "integrations",
                columns: new[] { "OwnerUserId", "Slug" }, unique: true, filter: "\"Origin\" = 'hub' AND \"Visibility\" = 'owner_only'");
            migrationBuilder.CreateIndex(name: "IX_mcp_servers_Name", table: "mcp_servers", column: "Name",
                unique: true, filter: "\"IsActive\" AND NOT (\"Origin\" = 'hub' AND \"Visibility\" = 'owner_only')");
            migrationBuilder.CreateIndex(name: "IX_mcp_servers_OwnerUserId_Name", table: "mcp_servers",
                columns: new[] { "OwnerUserId", "Name" }, unique: true, filter: "\"IsActive\" AND \"Origin\" = 'hub' AND \"Visibility\" = 'owner_only'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "CK_integrations_owner_only_has_owner", table: "integrations");
            migrationBuilder.DropCheckConstraint(name: "CK_mcp_servers_owner_only_has_owner", table: "mcp_servers");
            migrationBuilder.DropIndex(name: "IX_integrations_OwnerUserId_Name", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_integrations_OwnerUserId_Slug", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_mcp_servers_OwnerUserId_Name", table: "mcp_servers");
            migrationBuilder.DropIndex(name: "IX_integrations_Name", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_integrations_Slug", table: "integrations");
            migrationBuilder.DropIndex(name: "IX_mcp_servers_Name", table: "mcp_servers");

            // Fails if two rows now share a name or slug across audiences: going back has to be decided.
            migrationBuilder.CreateIndex(name: "IX_integrations_Name", table: "integrations", column: "Name",
                unique: true, filter: "\"IsActive\"");
            migrationBuilder.CreateIndex(name: "IX_integrations_Slug", table: "integrations", column: "Slug", unique: true);
            migrationBuilder.CreateIndex(name: "IX_mcp_servers_Name", table: "mcp_servers", column: "Name",
                unique: true, filter: "\"IsActive\"");
        }
    }
}
