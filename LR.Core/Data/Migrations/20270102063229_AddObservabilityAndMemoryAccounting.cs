using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddObservabilityAndMemoryAccounting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CpuPackageWatts",
                table: "NodeTelemetrySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "GpuMemClockMhz",
                table: "NodeTelemetrySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "GpuMemoryFreeBytes",
                table: "NodeTelemetrySamples",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "GpuPowerLimitWatts",
                table: "NodeTelemetrySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "GpuPowerWatts",
                table: "NodeTelemetrySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GpuPstate",
                table: "NodeTelemetrySamples",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "GpuSmClockMhz",
                table: "NodeTelemetrySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GpuThrottleReasons",
                table: "NodeTelemetrySamples",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcessesJson",
                table: "NodeTelemetrySamples",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DeviceMemoryEstimateMb",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HostMemoryEstimateMb",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "QueueWaitMs",
                table: "ApiRequestLogs",
                type: "REAL",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ServerMemoryStats",
                columns: table => new
                {
                    ServerInstanceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AgentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PresetId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MeasuredVramBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    PeakVramBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    MeasuredRssBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    PeakRssBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    GpuProcessCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    MeasuredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServerMemoryStats", x => x.ServerInstanceId);
                    table.ForeignKey(
                        name: "FK_ServerMemoryStats_ServerInstances_ServerInstanceId",
                        column: x => x.ServerInstanceId,
                        principalTable: "ServerInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ServerMemoryStats_AgentId",
                table: "ServerMemoryStats",
                column: "AgentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ServerMemoryStats");

            migrationBuilder.DropColumn(
                name: "CpuPackageWatts",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuMemClockMhz",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuMemoryFreeBytes",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuPowerLimitWatts",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuPowerWatts",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuPstate",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuSmClockMhz",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "GpuThrottleReasons",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "ProcessesJson",
                table: "NodeTelemetrySamples");

            migrationBuilder.DropColumn(
                name: "DeviceMemoryEstimateMb",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "HostMemoryEstimateMb",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "QueueWaitMs",
                table: "ApiRequestLogs");
        }
    }
}
