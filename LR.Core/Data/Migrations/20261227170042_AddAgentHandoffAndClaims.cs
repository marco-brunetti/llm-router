using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentHandoffAndClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HandoffCompletedAt",
                table: "RemoteAgents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HandoffNote",
                table: "RemoteAgents",
                type: "TEXT",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "HandoffStartedAt",
                table: "RemoteAgents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HandoffSummary",
                table: "RemoteAgents",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HandoffTargetName",
                table: "RemoteAgents",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HandoffTargetUrl",
                table: "RemoteAgents",
                type: "TEXT",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RouterDisplayName",
                table: "AgentSettings",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AgentHandoffCodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CodeHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PreferredAgentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UsedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentHandoffCodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PendingAgentClaims",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    PollTokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PreferredAgentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MachineId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Hostname = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Rid = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    CurrentRouterName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    CurrentRouterUrl = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CurrentConnectionActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    WorkloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingAgentClaims", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentHandoffCodes_CodeHash",
                table: "AgentHandoffCodes",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingAgentClaims_PollTokenHash",
                table: "PendingAgentClaims",
                column: "PollTokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentHandoffCodes");

            migrationBuilder.DropTable(
                name: "PendingAgentClaims");

            migrationBuilder.DropColumn(
                name: "HandoffCompletedAt",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "HandoffNote",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "HandoffStartedAt",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "HandoffSummary",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "HandoffTargetName",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "HandoffTargetUrl",
                table: "RemoteAgents");

            migrationBuilder.DropColumn(
                name: "RouterDisplayName",
                table: "AgentSettings");
        }
    }
}
