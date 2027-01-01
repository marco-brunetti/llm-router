using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// Registered external student target metadata. Safe identifiers only: endpoints, commands and
/// credentials stay in the local host registry and are never stored in the router DB.
/// </summary>
[Table("DevelopmentExternalTargets")]
public class DevelopmentExternalTarget
{
    [Key, MaxLength(128)]
    public string Alias { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Provider { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Model { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public string LimitsJson { get; set; } = "{}";

    public string DisclosureJson { get; set; } = "{}";

    public DateTimeOffset RegisteredAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? DisabledAt { get; set; }
}

/// <summary>Safe audit mirror of an explicit local operator external-disclosure consent.</summary>
[Table("DevelopmentExternalConsents")]
public class DevelopmentExternalConsent
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string Alias { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Provider { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Model { get; set; } = string.Empty;

    /// <summary>Approved read-scope glob patterns; edit scope alone never limits reads.</summary>
    public string ScopeJson { get; set; } = "[]";

    public bool SessionOnly { get; set; }

    public Guid? SessionId { get; set; }

    public DateTimeOffset GrantedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    [MaxLength(256)]
    public string? RevokedReason { get; set; }
}

/// <summary>
/// Durable per-attempt usage record independent of local artifacts and task summary. DedupKey is
/// unique per router installation so backfill and event replay never inflate totals.
/// </summary>
[Table("DevelopmentUsageRecords")]
public class DevelopmentUsageRecord
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [Required, MaxLength(512)]
    public string DedupKey { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    public Guid? SessionId { get; set; }

    public Guid TaskId { get; set; }

    public Guid? ParentTaskId { get; set; }

    public int AttemptNumber { get; set; }

    public Guid? AttemptId { get; set; }

    [MaxLength(32)]
    public string TaskKind { get; set; } = "implement";

    [MaxLength(32)]
    public string AttemptRole { get; set; } = "implementation";

    [MaxLength(32)]
    public string State { get; set; } = "unknown";

    [MaxLength(64)]
    public string Mode { get; set; } = "teacher-led";

    [MaxLength(64)]
    public string Quality { get; set; } = "balanced";

    [MaxLength(32)]
    public string TargetKind { get; set; } = "local";

    [MaxLength(128)]
    public string? TargetAlias { get; set; }

    [MaxLength(64)]
    public string? Provider { get; set; }

    [MaxLength(256)]
    public string? Model { get; set; }

    [MaxLength(256)]
    public string? WorkerPreset { get; set; }

    public int UsageMappingVersion { get; set; } = 1;

    public long? RawInput { get; set; }

    public long? RawOutput { get; set; }

    public long? RawReasoning { get; set; }

    public long? RawCacheRead { get; set; }

    public long? RawCacheWrite { get; set; }

    public long? TotalTokens { get; set; }

    [MaxLength(64)]
    public string UsageSource { get; set; } = "unavailable";

    [MaxLength(64)]
    public string? FailureCategory { get; set; }

    public int? RecoveredFromAttempt { get; set; }

    /// <summary>passed | failed | cancelled | blocked | interrupted | unknown</summary>
    [MaxLength(32)]
    public string Outcome { get; set; } = "unknown";

    public int? DurationMs { get; set; }

    /// <summary>measured | partial | missing | malformed | unavailable</summary>
    [MaxLength(32)]
    public string UsageStatus { get; set; } = "unavailable";

    public bool LegacyPartial { get; set; }

    public bool ExcludedFromVerified { get; set; }

    public bool Synthetic { get; set; }

    [MaxLength(64)]
    public string Provenance { get; set; } = "attempt_submission";

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Session-scoped teacher usage snapshot/entry (manual or validated import).</summary>
[Table("DevelopmentTeacherUsage")]
public class DevelopmentTeacherUsage
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [Required, MaxLength(512)]
    public string DedupKey { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    public Guid SessionId { get; set; }

    public Guid? TaskId { get; set; }

    [MaxLength(64)]
    public string TeacherClient { get; set; } = "other";

    [MaxLength(256)]
    public string TeacherModel { get; set; } = "unknown";

    [MaxLength(64)]
    public string? Provider { get; set; }

    [MaxLength(64)]
    public string MeasurementSource { get; set; } = "manual";

    [MaxLength(128)]
    public string SeriesId { get; set; } = string.Empty;

    /// <summary>cumulative_snapshot | manual_total | correction</summary>
    [MaxLength(32)]
    public string MeasurementKind { get; set; } = "manual_total";

    public long Sequence { get; set; }

    public string? ImportId { get; set; }

    public DateTimeOffset WindowStart { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset WindowEnd { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>complete | partial | mixed | reset | incomplete</summary>
    [MaxLength(32)]
    public string Completeness { get; set; } = "complete";

    [MaxLength(256)]
    public string? CompletenessReason { get; set; }

    public bool UserReported { get; set; } = true;

    /// <summary>True for synthetic fixtures/tests; excluded from real totals.</summary>
    public bool Synthetic { get; set; }

    /// <summary>session | task</summary>
    [MaxLength(32)]
    public string Attribution { get; set; } = "session";

    public int UsageMappingVersion { get; set; } = 1;

    public long? RawInput { get; set; }

    public long? RawOutput { get; set; }

    public long? RawReasoning { get; set; }

    public long? RawCacheRead { get; set; }

    public long? RawCacheWrite { get; set; }

    public long? TotalTokens { get; set; }

    public Guid? CorrectsId { get; set; }

    public Guid? SupersededById { get; set; }

    [MaxLength(128)]
    public string ImportPayloadHash { get; set; } = string.Empty;

    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Matched teacher-only baseline case (sanitized metadata and hashes only).</summary>
[Table("DevelopmentBaselines")]
public class DevelopmentBaseline
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [MaxLength(160)]
    public string Label { get; set; } = string.Empty;

    [MaxLength(64)]
    public string TeacherClient { get; set; } = string.Empty;

    [MaxLength(256)]
    public string TeacherModel { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? Provider { get; set; }

    [MaxLength(64)]
    public string CountingConvention { get; set; } = "usage-mapping-v1";

    [MaxLength(32)]
    public string? TeacherEffort { get; set; }

    [MaxLength(128)]
    public string StartingRevision { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string GoalFingerprint { get; set; } = string.Empty;

    /// <summary>historical | benchmark</summary>
    [MaxLength(32)]
    public string Method { get; set; } = "historical";

    [MaxLength(500)]
    public string? Notes { get; set; }

    /// <summary>True for synthetic fixtures/tests; excluded from real comparisons.</summary>
    public bool Synthetic { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("DevelopmentBaselineRuns")]
public class DevelopmentBaselineRun
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BaselineId { get; set; }

    [Required, MaxLength(160)]
    public string RunId { get; set; } = string.Empty;

    /// <summary>passed | failed | incomplete</summary>
    [MaxLength(32)]
    public string Outcome { get; set; } = "passed";

    public long? RawInput { get; set; }

    public long? RawOutput { get; set; }

    public long? RawReasoning { get; set; }

    public long? RawCacheRead { get; set; }

    public long? RawCacheWrite { get; set; }

    public long? TotalTokens { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    [MaxLength(256)]
    public string? FailureReason { get; set; }

    public int OrderIndex { get; set; }
}

/// <summary>Stored, linked savings comparison snapshot between a guided session and a baseline.</summary>
[Table("DevelopmentSavingsComparisons")]
public class DevelopmentSavingsComparison
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [Required, MaxLength(512)]
    public string DedupKey { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    public Guid SessionId { get; set; }

    public Guid BaselineId { get; set; }

    /// <summary>matched | unavailable</summary>
    [MaxLength(32)]
    public string Status { get; set; } = "unavailable";

    [MaxLength(128)]
    public string? Reason { get; set; }

    public long? BaselineTokens { get; set; }

    public long? GuidedTeacherTokens { get; set; }

    public long? TeacherSavings { get; set; }

    public double? SavingsPercent { get; set; }

    [MaxLength(32)]
    public string QualityOutcome { get; set; } = "unknown";

    public string BaselineRunIdsJson { get; set; } = "[]";

    public string TeacherUsageIdsJson { get; set; } = "[]";

    public string SnapshotJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// Sanitized teacher tool-call telemetry: aggregated calls, serialized byte counts, waits, retries
/// and failure categories. No prompts, paths, diffs, tool bodies or raw responses are stored.
/// </summary>
[Table("DevelopmentToolTelemetry")]
public class DevelopmentToolTelemetry
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [Required, MaxLength(512)]
    public string DedupKey { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    public Guid? SessionId { get; set; }

    public Guid? TaskId { get; set; }

    [MaxLength(64)]
    public string ToolName { get; set; } = string.Empty;

    public int Calls { get; set; } = 1;

    public long RequestBytes { get; set; }

    public long ResponseBytes { get; set; }

    public long WaitMs { get; set; }

    public long DurationMs { get; set; }

    public int ErrorCalls { get; set; }

    public int Retries { get; set; }

    [MaxLength(64)]
    public string? FailureCategory { get; set; }

    public bool Synthetic { get; set; }

    public DateTimeOffset FirstAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset LastAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Operator-supplied versioned model rate for optional cost comparison estimates.</summary>
[Table("DevelopmentRates")]
public class DevelopmentRate
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string RouterId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Provider { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Model { get; set; } = string.Empty;

    [MaxLength(16)]
    public string Currency { get; set; } = "USD";

    public DateTimeOffset EffectiveDate { get; set; } = DateTimeOffset.UtcNow;

    public double InputPerMillion { get; set; }

    public double OutputPerMillion { get; set; }

    public double? CacheReadPerMillion { get; set; }

    public double? CacheWritePerMillion { get; set; }

    [MaxLength(128)]
    public string Source { get; set; } = "operator";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
