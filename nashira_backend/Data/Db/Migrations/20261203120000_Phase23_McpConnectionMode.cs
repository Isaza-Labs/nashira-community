using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261203120000_Phase23_McpConnectionMode")]
    public partial class Phase23_McpConnectionMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing servers keep today's behaviour: auto-detect, no version pin.
            migrationBuilder.AddColumn<string>(
                name: "ConnectionMode",
                table: "mcp_servers",
                type: "text",
                nullable: false,
                defaultValue: "auto");

            migrationBuilder.AddColumn<string>(
                name: "ProtocolVersion",
                table: "mcp_servers",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "ProtocolVersion", table: "mcp_servers");
            migrationBuilder.DropColumn(name: "ConnectionMode", table: "mcp_servers");
        }
    }
}
