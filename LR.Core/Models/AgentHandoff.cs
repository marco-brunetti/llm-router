using System.ComponentModel.DataAnnotations;

namespace LR.Core.Models;

/// <summary>Where a pending node claim/transfer stands.</summary>
public enum PendingAgentClaimStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Expired = 3,
    Completed = 4,
}

/// <summary>
/// A node asking to connect to this router while it is still attached to another main. The
/// dashboard shows it as a busy-node prompt; approval lets the agent complete the switch after
/// it cleanly disconnects from the old main.
/// </summary>
public class PendingAgentClaim
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>SHA-256 of the bearer token the agent uses to poll/complete this claim.</summary>
    [Required, MaxLength(128)]
    public string PollTokenHash { get; set; } = string.Empty;

    public Guid? PreferredAgentId { get; set; }

    [MaxLength(128)]
    public string? MachineId { get; set; }

    [MaxLength(256)]
    public string? Hostname { get; set; }

    [MaxLength(32)]
    public string? Rid { get; set; }

    [MaxLength(256)]
    public string? CurrentRouterName { get; set; }

    [MaxLength(512)]
    public string? CurrentRouterUrl { get; set; }

    public bool CurrentConnectionActive { get; set; }

    public string? WorkloadJson { get; set; }

    public PendingAgentClaimStatus Status { get; set; } = PendingAgentClaimStatus.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}

/// <summary>A short-lived code generated on the receiving router for a specific node.</summary>
public class AgentHandoffCode
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string CodeHash { get; set; } = string.Empty;

    public Guid PreferredAgentId { get; set; }

    public bool AutoApprove { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
}

public enum PendingAgentTakeoverStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Expired = 3,
}

/// <summary>
/// A request from another router to take ownership of a node currently connected here. Shown as
/// a confirmation on this router's Nodes page; approving sends the stored handoff code to the agent.
/// </summary>
public class PendingAgentTakeover
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid AgentId { get; set; }

    [Required, MaxLength(256)]
    public string RequesterName { get; set; } = string.Empty;

    [Required, MaxLength(512)]
    public string RequesterUrl { get; set; } = string.Empty;

    [Required, MaxLength(1024)]
    public string HandoffCode { get; set; } = string.Empty;

    public PendingAgentTakeoverStatus Status { get; set; } = PendingAgentTakeoverStatus.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}
