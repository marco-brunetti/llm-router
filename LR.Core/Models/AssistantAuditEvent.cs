using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// Append-only audit record for router-assistant write proposals, approvals, denials and
/// executions. Deliberately stores only a hash/redacted summary of the arguments — never raw
/// secrets or full prompt/response content.
/// </summary>
[Table("AssistantAuditEvents")]
public class AssistantAuditEvent
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    [MaxLength(64)]
    public string ConversationId { get; set; } = string.Empty;

    /// <summary>"local" or "opencode".</summary>
    [MaxLength(32)]
    public string ModelSource { get; set; } = string.Empty;

    [MaxLength(256)]
    public string? ModelName { get; set; }

    /// <summary>"read" or "write".</summary>
    [MaxLength(16)]
    public string Mode { get; set; } = "read";

    [MaxLength(64)]
    public string ToolName { get; set; } = string.Empty;

    [MaxLength(32)]
    public string? TargetType { get; set; }

    [MaxLength(256)]
    public string? TargetName { get; set; }

    /// <summary>SHA-256 of the canonicalized arguments JSON.</summary>
    [MaxLength(64)]
    public string? ArgsHash { get; set; }

    /// <summary>Short redacted human-readable summary of the proposed/executed action.</summary>
    [MaxLength(1024)]
    public string? Summary { get; set; }

    /// <summary>proposed | approved | denied | executed | failed</summary>
    [MaxLength(32)]
    public string Outcome { get; set; } = string.Empty;

    [MaxLength(512)]
    public string? Error { get; set; }

    public int? DurationMs { get; set; }

    [MaxLength(64)]
    public string? RemoteIp { get; set; }
}
