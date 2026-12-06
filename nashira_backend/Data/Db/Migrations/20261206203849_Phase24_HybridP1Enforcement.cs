using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace nashira_backend.Data.Db.Migrations
{
    /// <inheritdoc />
    // Hybrid integrations P1: the per-tool enforcement tables (manifests, policies, grants,
    // exact-call approvals) and the Origin column on the two connection tables. Nothing is
    // enforced by this migration. Every existing row is "legacy", which keeps today's
    // behaviour; the new tables start empty. Scaffolded offline with EF Core's own migration
    // scaffolder (no dotnet-ef in the offline build), so the Designer and snapshot are generated.
    public partial class Phase24_HybridP1Enforcement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "mcp_servers",
                type: "text",
                nullable: false,
                defaultValue: "legacy");

            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "integrations",
                type: "text",
                nullable: false,
                defaultValue: "legacy");

            migrationBuilder.CreateTable(
                name: "call_approvals",
                columns: table => new
                {
                    ApprovalId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApproverUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: true),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    StepSeq = table.Column<int>(type: "integer", nullable: true),
                    ConnectionKind = table.Column<string>(type: "text", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialBindingId = table.Column<string>(type: "text", nullable: true),
                    ToolName = table.Column<string>(type: "text", nullable: false),
                    ToolSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ArgsSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Tier = table.Column<string>(type: "text", nullable: false),
                    ConfirmTextSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RedactedArgsPreview = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_call_approvals", x => x.ApprovalId);
                });

            migrationBuilder.CreateTable(
                name: "tool_grants",
                columns: table => new
                {
                    ToolGrantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionKind = table.Column<string>(type: "text", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolName = table.Column<string>(type: "text", nullable: false),
                    PrincipalUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    GrantedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantedToolSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_grants", x => x.ToolGrantId);
                });

            migrationBuilder.CreateTable(
                name: "tool_manifests",
                columns: table => new
                {
                    ToolManifestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionKind = table.Column<string>(type: "text", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionSeq = table.Column<int>(type: "integer", nullable: false),
                    ManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_manifests", x => x.ToolManifestId);
                });

            migrationBuilder.CreateTable(
                name: "tool_policies",
                columns: table => new
                {
                    ConnectionKind = table.Column<string>(type: "text", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolName = table.Column<string>(type: "text", nullable: false),
                    RiskTier = table.Column<string>(type: "text", nullable: false),
                    HeuristicTier = table.Column<string>(type: "text", nullable: false),
                    TierSource = table.Column<string>(type: "text", nullable: false),
                    Quarantined = table.Column<bool>(type: "boolean", nullable: false),
                    ReviewedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewedManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_policies", x => new { x.ConnectionKind, x.ConnectionId, x.ToolName });
                });

            migrationBuilder.CreateTable(
                name: "tool_manifest_entries",
                columns: table => new
                {
                    ToolManifestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolName = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: true),
                    InputSchemaJson = table.Column<string>(type: "text", nullable: false),
                    HintsJson = table.Column<string>(type: "text", nullable: true),
                    ToolSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_manifest_entries", x => new { x.ToolManifestId, x.ToolName });
                    table.ForeignKey(
                        name: "FK_tool_manifest_entries_tool_manifests_ToolManifestId",
                        column: x => x.ToolManifestId,
                        principalTable: "tool_manifests",
                        principalColumn: "ToolManifestId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_call_approvals_RequesterUserId_Status",
                table: "call_approvals",
                columns: new[] { "RequesterUserId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_tool_grants_one_live_per_user",
                table: "tool_grants",
                columns: new[] { "ConnectionKind", "ConnectionId", "ToolName", "PrincipalUserId" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL AND \"PrincipalUserId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_tool_grants_one_live_shared",
                table: "tool_grants",
                columns: new[] { "ConnectionKind", "ConnectionId", "ToolName" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL AND \"PrincipalUserId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_tool_manifests_ConnectionKind_ConnectionId_VersionSeq",
                table: "tool_manifests",
                columns: new[] { "ConnectionKind", "ConnectionId", "VersionSeq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tool_manifests_one_active",
                table: "tool_manifests",
                columns: new[] { "ConnectionKind", "ConnectionId" },
                unique: true,
                filter: "\"Status\" = 'active'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "call_approvals");

            migrationBuilder.DropTable(
                name: "tool_grants");

            migrationBuilder.DropTable(
                name: "tool_manifest_entries");

            migrationBuilder.DropTable(
                name: "tool_policies");

            migrationBuilder.DropTable(
                name: "tool_manifests");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "mcp_servers");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "integrations");
        }
    }
}
