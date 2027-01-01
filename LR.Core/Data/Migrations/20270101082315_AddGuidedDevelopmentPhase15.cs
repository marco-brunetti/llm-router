using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGuidedDevelopmentPhase15 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AttemptRole",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Model",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Synthetic",
                table: "DevelopmentTaskAttempts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TargetAlias",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetKind",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetSnapshotJson",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UsageRecordId",
                table: "DevelopmentTaskAttempts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ExternalEnabled",
                table: "DevelopmentSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FastTarget",
                table: "DevelopmentSettings",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ImplementationTarget",
                table: "DevelopmentSettings",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewTarget",
                table: "DevelopmentSettings",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RouterId",
                table: "DevelopmentSettings",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "UsageHistoryEnabled",
                table: "DevelopmentSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "UsageHistoryRetentionDays",
                table: "DevelopmentSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 365);

            migrationBuilder.CreateTable(
                name: "DevelopmentBaselines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    TeacherClient = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TeacherModel = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CountingConvention = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    StartingRevision = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    GoalFingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Method = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Synthetic = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentBaselines", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentExternalConsents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Alias = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    SessionOnly = table.Column<bool>(type: "INTEGER", nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    GrantedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedReason = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentExternalConsents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentExternalTargets",
                columns: table => new
                {
                    Alias = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    LimitsJson = table.Column<string>(type: "TEXT", nullable: false),
                    DisclosureJson = table.Column<string>(type: "TEXT", nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    DisabledAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentExternalTargets", x => x.Alias);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentRates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Currency = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    EffectiveDate = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    InputPerMillion = table.Column<double>(type: "REAL", nullable: false),
                    OutputPerMillion = table.Column<double>(type: "REAL", nullable: false),
                    CacheReadPerMillion = table.Column<double>(type: "REAL", nullable: true),
                    CacheWritePerMillion = table.Column<double>(type: "REAL", nullable: true),
                    Source = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentRates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentSavingsComparisons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    DedupKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BaselineId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    BaselineTokens = table.Column<long>(type: "INTEGER", nullable: true),
                    GuidedTeacherTokens = table.Column<long>(type: "INTEGER", nullable: true),
                    TeacherSavings = table.Column<long>(type: "INTEGER", nullable: true),
                    SavingsPercent = table.Column<double>(type: "REAL", nullable: true),
                    QualityOutcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    BaselineRunIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    TeacherUsageIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    SnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentSavingsComparisons", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentTeacherUsage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    DedupKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TeacherClient = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TeacherModel = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    MeasurementSource = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SeriesId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    MeasurementKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    ImportId = table.Column<string>(type: "TEXT", nullable: true),
                    WindowStart = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    WindowEnd = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Completeness = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    CompletenessReason = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    UserReported = table.Column<bool>(type: "INTEGER", nullable: false),
                    Synthetic = table.Column<bool>(type: "INTEGER", nullable: false),
                    Attribution = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    UsageMappingVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    RawInput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawOutput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawReasoning = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheRead = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheWrite = table.Column<long>(type: "INTEGER", nullable: true),
                    TotalTokens = table.Column<long>(type: "INTEGER", nullable: true),
                    CorrectsId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SupersededById = table.Column<Guid>(type: "TEXT", nullable: true),
                    ImportPayloadHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentTeacherUsage", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentUsageRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RouterId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    DedupKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentTaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AttemptNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    AttemptId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TaskKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    AttemptRole = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Quality = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TargetKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    TargetAlias = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Model = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    WorkerPreset = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    UsageMappingVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    RawInput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawOutput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawReasoning = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheRead = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheWrite = table.Column<long>(type: "INTEGER", nullable: true),
                    TotalTokens = table.Column<long>(type: "INTEGER", nullable: true),
                    UsageSource = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DurationMs = table.Column<int>(type: "INTEGER", nullable: true),
                    UsageStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    LegacyPartial = table.Column<bool>(type: "INTEGER", nullable: false),
                    ExcludedFromVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    Synthetic = table.Column<bool>(type: "INTEGER", nullable: false),
                    Provenance = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentUsageRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DevelopmentBaselineRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    BaselineId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RawInput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawOutput = table.Column<long>(type: "INTEGER", nullable: true),
                    RawReasoning = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheRead = table.Column<long>(type: "INTEGER", nullable: true),
                    RawCacheWrite = table.Column<long>(type: "INTEGER", nullable: true),
                    TotalTokens = table.Column<long>(type: "INTEGER", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    FailureReason = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    OrderIndex = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevelopmentBaselineRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DevelopmentBaselineRuns_DevelopmentBaselines_BaselineId",
                        column: x => x.BaselineId,
                        principalTable: "DevelopmentBaselines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentBaselineRuns_BaselineId_RunId",
                table: "DevelopmentBaselineRuns",
                columns: new[] { "BaselineId", "RunId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentBaselines_ProjectId_TeacherClient_TeacherModel_StartingRevision_GoalFingerprint",
                table: "DevelopmentBaselines",
                columns: new[] { "ProjectId", "TeacherClient", "TeacherModel", "StartingRevision", "GoalFingerprint" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentExternalConsents_ProjectId_Alias_RevokedAt",
                table: "DevelopmentExternalConsents",
                columns: new[] { "ProjectId", "Alias", "RevokedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentRates_Provider_Model_EffectiveDate",
                table: "DevelopmentRates",
                columns: new[] { "Provider", "Model", "EffectiveDate" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentSavingsComparisons_DedupKey",
                table: "DevelopmentSavingsComparisons",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentSavingsComparisons_ProjectId_SessionId_CreatedAt",
                table: "DevelopmentSavingsComparisons",
                columns: new[] { "ProjectId", "SessionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTeacherUsage_DedupKey",
                table: "DevelopmentTeacherUsage",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentTeacherUsage_ProjectId_SessionId_RecordedAt",
                table: "DevelopmentTeacherUsage",
                columns: new[] { "ProjectId", "SessionId", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentUsageRecords_DedupKey",
                table: "DevelopmentUsageRecords",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentUsageRecords_ProjectId_SessionId_CompletedAt",
                table: "DevelopmentUsageRecords",
                columns: new[] { "ProjectId", "SessionId", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentUsageRecords_RouterId_ProjectId",
                table: "DevelopmentUsageRecords",
                columns: new[] { "RouterId", "ProjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_DevelopmentUsageRecords_TaskId_AttemptNumber",
                table: "DevelopmentUsageRecords",
                columns: new[] { "TaskId", "AttemptNumber" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DevelopmentBaselineRuns");

            migrationBuilder.DropTable(
                name: "DevelopmentExternalConsents");

            migrationBuilder.DropTable(
                name: "DevelopmentExternalTargets");

            migrationBuilder.DropTable(
                name: "DevelopmentRates");

            migrationBuilder.DropTable(
                name: "DevelopmentSavingsComparisons");

            migrationBuilder.DropTable(
                name: "DevelopmentTeacherUsage");

            migrationBuilder.DropTable(
                name: "DevelopmentUsageRecords");

            migrationBuilder.DropTable(
                name: "DevelopmentBaselines");

            migrationBuilder.DropColumn(
                name: "AttemptRole",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "Model",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "Synthetic",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "TargetAlias",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "TargetKind",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "TargetSnapshotJson",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "UsageRecordId",
                table: "DevelopmentTaskAttempts");

            migrationBuilder.DropColumn(
                name: "ExternalEnabled",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "FastTarget",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "ImplementationTarget",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "ReviewTarget",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "RouterId",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "UsageHistoryEnabled",
                table: "DevelopmentSettings");

            migrationBuilder.DropColumn(
                name: "UsageHistoryRetentionDays",
                table: "DevelopmentSettings");
        }
    }
}
