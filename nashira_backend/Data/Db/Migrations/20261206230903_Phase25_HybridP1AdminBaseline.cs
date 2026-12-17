using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Hybrid P1: the heuristic tier in force when an admin last set a tool's tier, so a sync lifts
    // the admin's override only when the heuristic rises above what the admin saw. Nullable, no
    // backfill: rows without it fall back to the heuristic stored by the last sync, as before.
    public partial class Phase25_HybridP1AdminBaseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AdminBaselineTier",
                table: "tool_policies",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AdminBaselineTier",
                table: "tool_policies");
        }
    }
}
