using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// Latest measured (and peak) device-VRAM and host-RSS footprint of a server's process tree,
/// reported by its agent. One row per server; nullable when no measurement is available.
/// </summary>
[Table("ServerMemoryStats")]
public class ServerMemoryStats
{
    [Key]
    public Guid ServerInstanceId { get; set; }

    /// <summary>The agent that reported the measurement, or null for router-local measurements.</summary>
    public Guid? AgentId { get; set; }

    /// <summary>The active preset the measurement belongs to (stale measurements are ignored).</summary>
    public Guid? PresetId { get; set; }

    /// <summary>Latest measured VRAM in bytes (sum of the server's process tree).</summary>
    public long? MeasuredVramBytes { get; set; }

    /// <summary>Highest measured VRAM seen for the current preset in bytes.</summary>
    public long? PeakVramBytes { get; set; }

    /// <summary>Latest measured RSS in bytes (sum of the server's process tree).</summary>
    public long? MeasuredRssBytes { get; set; }

    /// <summary>Highest measured RSS seen for the current preset in bytes.</summary>
    public long? PeakRssBytes { get; set; }

    /// <summary>Number of live processes in the measured process tree.</summary>
    public int GpuProcessCount { get; set; }

    /// <summary>Measurement source (e.g. <c>agent</c>); null when never measured.</summary>
    [MaxLength(32)]
    public string? Source { get; set; }

    /// <summary>When the values were last reported.</summary>
    public DateTimeOffset MeasuredAt { get; set; } = DateTimeOffset.UtcNow;

    public ServerInstance? ServerInstance { get; set; }
}
