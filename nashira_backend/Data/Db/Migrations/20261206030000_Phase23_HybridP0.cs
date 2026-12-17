using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Hybrid integrations P0: ownership metadata on the three connection tables, plus the
    // record of whether a spec's AllowPrivateNetwork was chosen explicitly. Nothing enforces
    // these yet. Every existing row keeps today's behaviour: visibility "shared", trust
    // "custom", owner = whoever created it (null stays null), private-network choice "not
    // recorded" (false). No existing column is changed.
    public partial class Phase23_HybridP0 : Migration
    {
        private static readonly string[] Tables = ["mcp_servers", "integrations", "ai_api_specs"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                migrationBuilder.AddColumn<Guid>(
                    name: "OwnerUserId",
                    table: table,
                    type: "uuid",
                    nullable: true);

                migrationBuilder.AddColumn<string>(
                    name: "Visibility",
                    table: table,
                    type: "text",
                    nullable: false,
                    // Existing rows are shared: that is how every one of them behaves today.
                    // Edited from the generated "" on purpose.
                    defaultValue: "shared");

                migrationBuilder.AddColumn<string>(
                    name: "TrustState",
                    table: table,
                    type: "text",
                    nullable: false,
                    // Nothing has been reviewed under the new model yet. Edited from "".
                    defaultValue: "custom");

                // Owner backfill. CreatedBy null stays null: inventing an owner would hand a
                // shared row to someone who never had it.
                migrationBuilder.Sql($"UPDATE {table} SET \"OwnerUserId\" = \"CreatedBy\" WHERE \"OwnerUserId\" IS NULL;");
            }

            migrationBuilder.AddColumn<bool>(
                name: "AllowPrivateNetworkExplicit",
                table: "ai_api_specs",
                type: "boolean",
                nullable: false,
                // Not recorded before this release: every existing row counts as not explicit.
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowPrivateNetworkExplicit",
                table: "ai_api_specs");

            foreach (var table in Tables)
            {
                migrationBuilder.DropColumn(name: "TrustState", table: table);
                migrationBuilder.DropColumn(name: "Visibility", table: table);
                migrationBuilder.DropColumn(name: "OwnerUserId", table: table);
            }
        }
    }
}
