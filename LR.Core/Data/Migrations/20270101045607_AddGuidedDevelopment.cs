using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGuidedDevelopment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DevelopmentCredentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    TokenPrefix = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Scopes = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ReplacedById = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentCredentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentLeases",
                columns: table => new
                {
                    LeaseKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    HolderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    FencingToken = table.Column<long>(type: "INTEGER", nullable: false),
                    AcquiredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentLeases", x => x.LeaseKey);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentProjectPreferences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProjectAlias = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    OverridesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentProjectPreferences", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ClientId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProjectAlias = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    OverridesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    DefaultMode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DefaultQuality = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ImplementationPreset = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    FastPreset = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    ReviewPreset = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Integration = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    MaxAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskDeadlineSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    ColdStartAllowanceSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    ReportLimitBytes = table.Column<int>(type: "INTEGER", nullable: false),
                    ReviewTriggersJson = table.Column<string>(type: "TEXT", nullable: true),
                    RequireReviewBeforeApply = table.Column<bool>(type: "INTEGER", nullable: true),
                    ReportBatchRoutine = table.Column<bool>(type: "INTEGER", nullable: true),
                    EscalateRepeatedFailures = table.Column<int>(type: "INTEGER", nullable: true),
                    EvidenceRetentionDays = table.Column<int>(type: "INTEGER", nullable: false),
                    AllowLanAdmin = table.Column<bool>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentTasks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProjectAlias = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ParentTaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Objective = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    ConstraintsJson = table.Column<string>(type: "TEXT", nullable: false),
                    AcceptanceJson = table.Column<string>(type: "TEXT", nullable: false),
                    CheckIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewRequested = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Quality = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    PolicySnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                    PolicyVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    BaseCommit = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    BaseBranch = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    DiffDigest = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    EvidenceJson = table.Column<string>(type: "TEXT", nullable: true),
                    UsageJson = table.Column<string>(type: "TEXT", nullable: true),
                    ChangedPathsJson = table.Column<string>(type: "TEXT", nullable: true),
                    LastFailureCode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    DeadlineAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    AppliedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentTasks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DevelopmentTasks_DevelopmentSessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "DevelopmentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentTaskAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AttemptNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    WorkerPreset = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    ProcessSuccess = table.Column<bool>(type: "INTEGER", nullable: true),
                    TaskSuccess = table.Column<bool>(type: "INTEGER", nullable: true),
                    ExitCode = table.Column<int>(type: "INTEGER", nullable: true),
                    DurationMs = table.Column<int>(type: "INTEGER", nullable: true),
                    BaseCommit = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    DiffDigest = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ChangedPathsJson = table.Column<string>(type: "TEXT", nullable: true),
                    ChecksJson = table.Column<string>(type: "TEXT", nullable: true),
                    EvidenceJson = table.Column<string>(type: "TEXT", nullable: true),
                    UsageJson = table.Column<string>(type: "TEXT", nullable: true),
                    FailureCode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    Guidance = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ArtifactHandle = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentTaskAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DevelopmentTaskAttempts_DevelopmentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "DevelopmentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentTaskControls",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RequestedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentTaskControls", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DevelopmentTaskControls_DevelopmentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "DevelopmentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentTaskEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    Type = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentTaskEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DevelopmentTaskEvents_DevelopmentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "DevelopmentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentCredentials_ProjectId_Enabled",
                table: "DevelopmentCredentials",
                columns: new[] { "ProjectId", "Enabled" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentCredentials_TokenHash",
                table: "DevelopmentCredentials",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentLeases_TaskId_HolderId",
                table: "DevelopmentLeases",
                columns: new[] { "TaskId", "HolderId" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentProjectPreferences_ProjectId",
                table: "DevelopmentProjectPreferences",
                column: "ProjectId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentSessions_ClientId_ProjectId_IdempotencyKey",
                table: "DevelopmentSessions",
                columns: new[] { "ClientId", "ProjectId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentSessions_ProjectId_State",
                table: "DevelopmentSessions",
                columns: new[] { "ProjectId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTaskAttempts_TaskId_AttemptNumber",
                table: "DevelopmentTaskAttempts",
                columns: new[] { "TaskId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTaskControls_TaskId_State",
                table: "DevelopmentTaskControls",
                columns: new[] { "TaskId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTaskEvents_TaskId_Sequence",
                table: "DevelopmentTaskEvents",
                columns: new[] { "TaskId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTasks_ProjectId_IdempotencyKey",
                table: "DevelopmentTasks",
                columns: new[] { "ProjectId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTasks_ProjectId_State",
                table: "DevelopmentTasks",
                columns: new[] { "ProjectId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTasks_SessionId_CreatedAt",
                table: "DevelopmentTasks",
                columns: new[] { "SessionId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DevelopmentCredentials");

            migrationBuilder.DropTable(
                name: "DevelopmentLeases");

            migrationBuilder.DropTable(
                name: "DevelopmentProjectPreferences");

            migrationBuilder.DropTable(
                name: "DevelopmentSettings");

            migrationBuilder.DropTable(
                name: "DevelopmentTaskAttempts");

            migrationBuilder.DropTable(
                name: "DevelopmentTaskControls");

            migrationBuilder.DropTable(
                name: "DevelopmentTaskEvents");

            migrationBuilder.DropTable(
                name: "DevelopmentTasks");

            migrationBuilder.DropTable(
                name: "DevelopmentSessions");
        }
    }
}
