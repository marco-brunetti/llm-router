using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNodeTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NodeTelemetrySamples",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Timestamp = table.Column<string>(type: "TEXT", nullable: false),
                    CpuPercent = table.Column<double>(type: "REAL", nullable: true),
                    CpuTemperatureC = table.Column<double>(type: "REAL", nullable: true),
                    MemoryTotalBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    MemoryUsedBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    GpuCount = table.Column<int>(type: "INTEGER", nullable: false),
                    GpuName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    GpuUtilizationPercent = table.Column<double>(type: "REAL", nullable: true),
                    GpuTemperatureC = table.Column<double>(type: "REAL", nullable: true),
                    GpuMemoryUsedBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    GpuMemoryTotalBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    GpusJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NodeTelemetrySamples", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NodeTelemetrySamples_RemoteAgents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "RemoteAgents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NodeTelemetrySamples_AgentId_Timestamp",
                table: "NodeTelemetrySamples",
                columns: new[] { "AgentId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_NodeTelemetrySamples_Timestamp",
                table: "NodeTelemetrySamples",
                column: "Timestamp");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NodeTelemetrySamples");
        }
    }
}
