using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGuidedDevelopmentPhase17 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FailureCategory",
                table: "DevelopmentUsageRecords",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecoveredFromAttempt",
                table: "DevelopmentUsageRecords",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureCategory",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecoveredFromAttempt",
                table: "DevelopmentTaskAttempts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DefaultTeacherEffort",
                table: "DevelopmentSettings",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "standard");

            migrationBuilder.AddColumn<string>(
                name: "TeacherEffort",
                table: "DevelopmentBaselines",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DevelopmentToolTelemetry",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    DedupKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ToolName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Calls = table.Column<int>(type: "INTEGER", nullable: false),
                    RequestBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    ResponseBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    WaitMs = table.Column<long>(type: "INTEGER", nullable: false),
                    DurationMs = table.Column<long>(type: "INTEGER", nullable: false),
                    ErrorCalls = table.Column<int>(type: "INTEGER", nullable: false),
                    Retries = table.Column<int>(type: "INTEGER", nullable: false),
                    FailureCategory = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Synthetic = table.Column<bool>(type: "INTEGER", nullable: false),
                    FirstAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentToolTelemetry", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentToolTelemetry_DedupKey",
                table: "DevelopmentToolTelemetry",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentToolTelemetry_ProjectId_SessionId_RecordedAt",
                table: "DevelopmentToolTelemetry",
                columns: new[] { "ProjectId", "SessionId", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentToolTelemetry_RouterId_ProjectId",
                table: "DevelopmentToolTelemetry",
                columns: new[] { "RouterId", "ProjectId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DevelopmentToolTelemetry");

            migrationBuilder.DropColumn(
                name: "FailureCategory",
                table: "DevelopmentUsageRecords");

            migrationBuilder.DropColumn(
                name: "RecoveredFromAttempt",
                table: "DevelopmentUsageRecords");

            migrationBuilder.DropColumn(
                name: "FailureCategory",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "RecoveredFromAttempt",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "DefaultTeacherEffort",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "TeacherEffort",
                table: "DevelopmentBaselines");
        }
    }
}
