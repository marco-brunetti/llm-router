using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// Singleton row holding dashboard-side Guided Development defaults. Feature is disabled by
/// default; enabling requires authenticated local administration. Phase 1 only supports the
/// teacher-led mode; router-led/local-led are stored/visible as unavailable choices only.
/// </summary>
[Table("DevelopmentSettings")]
public class DevelopmentSettings
{
    [Key]
    public int Id { get; set; } = 1;

    [MaxLength(64)]
    public string RouterId { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    [MaxLength(64)]
    public string DefaultMode { get; set; } = "teacher-led";

    [MaxLength(64)]
    public string DefaultQuality { get; set; } = "balanced";

    [MaxLength(32)]
    public string DefaultTeacherEffort { get; set; } = "standard";

    [MaxLength(256)]
    public string? ImplementationPreset { get; set; } = "basalt-Agent-Venus-35B-A3B-NVFP4";

    [MaxLength(256)]
    public string? FastPreset { get; set; }

    [MaxLength(256)]
    public string? ReviewPreset { get; set; }

    [MaxLength(320)]
    public string? ImplementationTarget { get; set; }

    [MaxLength(320)]
    public string? FastTarget { get; set; }

    [MaxLength(320)]
    public string? ReviewTarget { get; set; }

    /// <summary>External student targets are off by default; local-only use needs no credentials.</summary>
    public bool ExternalEnabled { get; set; }

    /// <summary>Usage history collection is enabled by default; opt out to stop new records.</summary>
    public bool UsageHistoryEnabled { get; set; } = true;

    /// <summary>0 = keep until manual deletion. Independent of local artifact retention.</summary>
    public int UsageHistoryRetentionDays { get; set; } = 365;

    [MaxLength(64)]
    public string Integration { get; set; } = "review-before-apply";

    public int MaxAttempts { get; set; } = 3;

    public int TaskDeadlineSeconds { get; set; } = 1800;

    public int ColdStartAllowanceSeconds { get; set; } = 300;

    public int ReportLimitBytes { get; set; } = 4096;

    /// <summary>Null means use the selected quality profile's review triggers.</summary>
    public string? ReviewTriggersJson { get; set; }

    /// <summary>Null means use the selected quality profile default.</summary>
    public bool? RequireReviewBeforeApply { get; set; }

    /// <summary>Null means use the selected quality profile default.</summary>
    public bool? ReportBatchRoutine { get; set; }

    /// <summary>Null means use the selected quality profile default.</summary>
    public int? EscalateRepeatedFailures { get; set; }

    public int EvidenceRetentionDays { get; set; } = 7;

    public bool AllowLanAdmin { get; set; }

    public long Revision { get; set; } = 1;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Optional project-scoped policy overrides (central; keyed by opaque project id).</summary>
[Table("DevelopmentProjectPreferences")]
public class DevelopmentProjectPreferences
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? ProjectAlias { get; set; }

    public string OverridesJson { get; set; } = "{}";

    public long Revision { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>An explicit guided-mode conversation/session. Normal client sessions stay unguided.</summary>
[Table("DevelopmentSessions")]
public class DevelopmentSession
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string ClientId { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? ProjectAlias { get; set; }

    /// <summary>active | paused | closed</summary>
    [MaxLength(32)]
    public string State { get; set; } = "active";

    public string OverridesJson { get; set; } = "{}";

    public long Revision { get; set; } = 1;

    [MaxLength(128)]
    public string? IdempotencyKey { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>Durable task ledger entry (sanitized metadata only; artifacts stay local).</summary>
[Table("DevelopmentTasks")]
public class DevelopmentTask
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? ProjectAlias { get; set; }

    public Guid? SessionId { get; set; }

    public Guid? ParentTaskId { get; set; }

    /// <summary>implement | inspect | review</summary>
    [MaxLength(32)]
    public string Kind { get; set; } = "implement";

    [MaxLength(4000)]
    public string Objective { get; set; } = string.Empty;

    public string ScopeJson { get; set; } = "[]";
    public string ConstraintsJson { get; set; } = "[]";
    public string AcceptanceJson { get; set; } = "[]";
    public string CheckIdsJson { get; set; } = "[]";

    [MaxLength(64)]
    public string? ReviewRequested { get; set; }

    [MaxLength(64)]
    public string Mode { get; set; } = "teacher-led";

    [MaxLength(64)]
    public string Quality { get; set; } = "balanced";

    /// <summary>
    /// queued | preparing | running | validating | awaiting_review | applying | completed |
    /// blocked | paused | cancelling | cancelled | failed | interrupted | conflict
    /// </summary>
    [MaxLength(32)]
    public string State { get; set; } = "queued";

    public long Revision { get; set; } = 1;

    public int AttemptCount { get; set; }

    public int MaxAttempts { get; set; } = 3;

    public string PolicySnapshotJson { get; set; } = "{}";

    public int PolicyVersion { get; set; } = 1;

    [MaxLength(128)]
    public string? BaseCommit { get; set; }

    [MaxLength(256)]
    public string? BaseBranch { get; set; }

    [MaxLength(128)]
    public string? DiffDigest { get; set; }

    /// <summary>Compact sanitized summary (counts, changed paths, checks, unverified, risks, question, usage).</summary>
    public string? EvidenceJson { get; set; }

    public string? UsageJson { get; set; }

    public string? ChangedPathsJson { get; set; }

    [MaxLength(128)]
    public string? LastFailureCode { get; set; }

    [MaxLength(1024)]
    public string? ErrorMessage { get; set; }

    [MaxLength(128)]
    public string? IdempotencyKey { get; set; }

    public DateTimeOffset? DeadlineAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? AppliedAt { get; set; }

    public DateTimeOffset? LastHeartbeatAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("DevelopmentTaskAttempts")]
public class DevelopmentTaskAttempt
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TaskId { get; set; }

    public int AttemptNumber { get; set; }

    [MaxLength(32)]
    public string Kind { get; set; } = "initial";

    [MaxLength(32)]
    public string State { get; set; } = "running";

    [MaxLength(256)]
    public string? WorkerPreset { get; set; }

    [MaxLength(32)]
    public string? AttemptRole { get; set; }

    [MaxLength(32)]
    public string? TargetKind { get; set; }

    [MaxLength(128)]
    public string? TargetAlias { get; set; }

    [MaxLength(64)]
    public string? Provider { get; set; }

    [MaxLength(256)]
    public string? Model { get; set; }

    public string? TargetSnapshotJson { get; set; }

    public Guid? UsageRecordId { get; set; }
    public bool UsageHistorySuppressed { get; set; }

    /// <summary>True for synthetic/test runs; kept separate from real usage history totals.</summary>
    public bool Synthetic { get; set; }

    public bool? ProcessSuccess { get; set; }

    public bool? TaskSuccess { get; set; }

    public int? ExitCode { get; set; }

    public int? DurationMs { get; set; }

    [MaxLength(128)]
    public string? BaseCommit { get; set; }

    [MaxLength(128)]
    public string? DiffDigest { get; set; }

    public string? ChangedPathsJson { get; set; }

    public string? ChecksJson { get; set; }

    public string? EvidenceJson { get; set; }

    public string? UsageJson { get; set; }

    [MaxLength(128)]
    public string? FailureCode { get; set; }

    [MaxLength(64)]
    public string? FailureCategory { get; set; }

    public int? RecoveredFromAttempt { get; set; }

    [MaxLength(1024)]
    public string? ErrorMessage { get; set; }

    [MaxLength(2000)]
    public string? Guidance { get; set; }

    [MaxLength(256)]
    public string? ArtifactHandle { get; set; }

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("DevelopmentTaskEvents")]
public class DevelopmentTaskEvent
{
    [Key]
    public long Id { get; set; }

    public Guid TaskId { get; set; }

    public long Sequence { get; set; }

    [MaxLength(64)]
    public string Type { get; set; } = "event";

    public string PayloadJson { get; set; } = "{}";

    [MaxLength(64)]
    public string PayloadHash { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Source { get; set; } = "bridge";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("DevelopmentTaskControls")]
public class DevelopmentTaskControl
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TaskId { get; set; }

    /// <summary>pause | resume | cancel</summary>
    [MaxLength(32)]
    public string Action { get; set; } = string.Empty;

    /// <summary>requested | acknowledged | failed</summary>
    [MaxLength(32)]
    public string State { get; set; } = "requested";

    [MaxLength(64)]
    public string RequestedBy { get; set; } = "dashboard";

    [MaxLength(512)]
    public string? Message { get; set; }

    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? AcknowledgedAt { get; set; }
}

/// <summary>Scoped bridge credential (hash stored; raw token shown once at creation/rotation).</summary>
[Table("DevelopmentCredentials")]
public class DevelopmentCredential
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(160)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string TokenHash { get; set; } = string.Empty;

    [MaxLength(16)]
    public string TokenPrefix { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string ProjectId { get; set; } = string.Empty;

    [MaxLength(128)]
    public string Scopes { get; set; } = "bridge";

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public Guid? ReplacedById { get; set; }
}

/// <summary>Expiring lease with fencing token (one row per key; holder/fence updated in place).</summary>
[Table("DevelopmentLeases")]
public class DevelopmentLease
{
    [Key, MaxLength(256)]
    public string LeaseKey { get; set; } = string.Empty;

    [MaxLength(128)]
    public string HolderId { get; set; } = string.Empty;

    public Guid? TaskId { get; set; }

    [MaxLength(128)]
    public string? ProjectId { get; set; }

    public long FencingToken { get; set; }

    public DateTimeOffset AcquiredAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ReleasedAt { get; set; }
}
