using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Built-in skill edits move from the container filesystem to the database. Before this, PUT
    // /api/skills/builtin/{name} overwrote /app/Skills/*.md in place: that fails on a read-only root
    // filesystem, is lost on every redeploy, and is invisible to other replicas. Now an edit is a row here,
    // served in place of the shipped file while it exists; a reset deletes the row. At most one row per
    // skill (Name unique, no soft delete). Up creates an empty table: edits made on disk before this are not
    // imported (the shipped content is not stored anywhere to tell an edit from it; see CHANGELOG). Down drops
    // the table, and with it every stored edit.
    public partial class Phase27_BuiltinSkillOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "builtin_skill_overrides",
                columns: table => new
                {
                    BuiltinSkillOverrideId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_builtin_skill_overrides", x => x.BuiltinSkillOverrideId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_builtin_skill_overrides_Name",
                table: "builtin_skill_overrides",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "builtin_skill_overrides");
        }
    }
}
