using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// One periodic hardware telemetry sample reported by a remote agent node (CPU, memory, GPU).
/// </summary>
[Table("NodeTelemetrySamples")]
public class NodeTelemetrySample
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    /// <summary>The remote agent (node) this sample belongs to.</summary>
    [Required]
    public Guid AgentId { get; set; }

    /// <summary>When the sample was recorded (stored as round-trip UTC text).</summary>
    [Required]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>CPU busy percentage (0–100); null when unavailable.</summary>
    public double? CpuPercent { get; set; }

    /// <summary>CPU temperature in °C; null when unavailable.</summary>
    public double? CpuTemperatureC { get; set; }

    /// <summary>Total physical memory in bytes; null when unavailable.</summary>
    public long? MemoryTotalBytes { get; set; }

    /// <summary>Used physical memory in bytes (total − available); null when unavailable.</summary>
    public long? MemoryUsedBytes { get; set; }

    /// <summary>Number of GPUs reported by the agent.</summary>
    public int GpuCount { get; set; }

    /// <summary>First GPU name, or a joined summary when several distinct GPUs are reported.</summary>
    [MaxLength(256)]
    public string? GpuName { get; set; }

    /// <summary>Maximum GPU utilization percentage across reported GPUs; null when unavailable.</summary>
    public double? GpuUtilizationPercent { get; set; }

    /// <summary>Maximum GPU temperature in °C across reported GPUs; null when unavailable.</summary>
    public double? GpuTemperatureC { get; set; }

    /// <summary>Sum of used GPU memory in bytes across GPUs; null when no GPU reported usage.</summary>
    public long? GpuMemoryUsedBytes { get; set; }

    /// <summary>Sum of total GPU memory in bytes across GPUs; null when no GPU reported capacity.</summary>
    public long? GpuMemoryTotalBytes { get; set; }

    /// <summary>Full <c>Gpus</c> list from the agent's status message, serialized as JSON.</summary>
    [Column(TypeName = "TEXT")]
    public string? GpusJson { get; set; }

    // ── Power / clocks / throttle telemetry (all nullable; agent sensors vary) ──

    /// <summary>Sum of GPU power draw in watts across GPUs; null when unavailable.</summary>
    public double? GpuPowerWatts { get; set; }

    /// <summary>Sum of enforced GPU power limits in watts; null when unavailable.</summary>
    public double? GpuPowerLimitWatts { get; set; }

    /// <summary>Maximum SM clock in MHz across GPUs; null when unavailable.</summary>
    public double? GpuSmClockMhz { get; set; }

    /// <summary>Maximum memory clock in MHz across GPUs; null when unavailable.</summary>
    public double? GpuMemClockMhz { get; set; }

    /// <summary>Sum of free GPU memory in bytes; null when unavailable.</summary>
    public long? GpuMemoryFreeBytes { get; set; }

    /// <summary>First reported GPU performance state (e.g. P8); null when unavailable.</summary>
    [MaxLength(16)]
    public string? GpuPstate { get; set; }

    /// <summary>Comma-separated active non-idle throttle reasons (e.g. sw_power_cap).</summary>
    [MaxLength(256)]
    public string? GpuThrottleReasons { get; set; }

    /// <summary>CPU package power in watts (RAPL on Linux, root agent); null when unavailable.</summary>
    public double? CpuPackageWatts { get; set; }

    /// <summary>Per-process GPU/RSS snapshot from the agent, serialized as JSON.</summary>
    [Column(TypeName = "TEXT")]
    public string? ProcessesJson { get; set; }
}
