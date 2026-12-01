using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServerPriorityAndPerAgentModelPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LocalModels_AgentId",
                table: "LocalModels");

            migrationBuilder.DropIndex(
                name: "IX_LocalModels_FilePath",
                table: "LocalModels");

            migrationBuilder.AddColumn<int>(
                name: "Priority",
                table: "ServerInstances",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_LocalModels_AgentId_FilePath",
                table: "LocalModels",
                columns: new[] { "AgentId", "FilePath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LocalModels_FilePath",
                table: "LocalModels",
                column: "FilePath",
                unique: true,
                filter: "\"AgentId\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LocalModels_AgentId_FilePath",
                table: "LocalModels");

            migrationBuilder.DropIndex(
                name: "IX_LocalModels_FilePath",
                table: "LocalModels");

            migrationBuilder.DropColumn(
                name: "Priority",
                table: "ServerInstances");

            migrationBuilder.CreateIndex(
                name: "IX_LocalModels_AgentId",
                table: "LocalModels",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_LocalModels_FilePath",
                table: "LocalModels",
                column: "FilePath",
                unique: true);
        }
    }
}
