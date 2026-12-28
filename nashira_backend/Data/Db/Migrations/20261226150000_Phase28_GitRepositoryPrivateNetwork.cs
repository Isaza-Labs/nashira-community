using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Git repositories get the same explicit private-network opt-in as integrations, MCP servers and
    // notification channels. Before this, clone, fetch and push went to whatever HTTPS URL the row held,
    // with no egress check at all, so a repository URL could point the Git client at loopback, the cloud
    // metadata address or any internal HTTPS service. Now every network operation runs the URL guard first;
    // RFC 1918 and carrier-grade NAT destinations pass only when this column is true, and loopback,
    // link-local and metadata destinations are refused whatever it says.
    //
    // Existing rows get false. A repository hosted on a private address stops cloning, fetching and pushing
    // until an Admin sets allow_private_network on it (see CHANGELOG). Down drops the column.
    public partial class Phase28_GitRepositoryPrivateNetwork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowPrivateNetwork",
                table: "git_repositories",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowPrivateNetwork",
                table: "git_repositories");
        }
    }
}
