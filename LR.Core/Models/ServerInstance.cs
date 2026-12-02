using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// Represents a managed inference server instance.
/// </summary>
[Table("ServerInstances")]
public class ServerInstance
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The server engine (e.g., llama.cpp, Ollama) this instance runs.
    /// </summary>
    public ServerEngine Engine { get; set; }
    public ServerStatus Status { get; set; }
    public bool IsHealthy { get; set; }

    /// <summary>
    /// The ID of the currently active preset, if any.
    /// </summary>
    public Guid? ActivePresetId { get; set; }

    /// <summary>
    /// Base URL where the server is listening (set after start).
    /// </summary>
    [MaxLength(512)]
    public string? Url { get; set; }

    /// <summary>
    /// Optional port override for the backend process.
    /// </summary>
    public int? Port { get; set; }

    /// <summary>
    /// The last error message recorded for this server (e.g., crash reason, health check failure).
    /// </summary>
    [MaxLength(2048)]
    public string? LastErrorMessage { get; set; }

    /// <summary>
    /// When the last error occurred on this server.
    /// </summary>
    public DateTime? LastErrorTime { get; set; }

    /// <summary>
    /// How many times this server has been auto-restarted since its last manual start.
    /// </summary>
    public int RestartCount { get; set; }

    /// <summary>
    /// Maximum number of auto-restart attempts before giving up and marking the server as Error.
    /// </summary>
    public int MaxRestarts { get; set; } = 3;

    /// <summary>
    /// Servers sharing a GPU set the same group name (e.g. <c>gpu0</c>). Before one of them
    /// starts a model, least-recently-used idle servers in the group are stopped until the
    /// estimated footprints fit the group's <see cref="Models.MemoryGroup.BudgetMb"/>. Null = unmanaged.
    /// </summary>
    [MaxLength(64)]
    public string? MemoryGroup { get; set; }

    /// <summary>Stop the server after this many minutes without requests. Null/0 = never.</summary>
    public int? IdleUnloadMinutes { get; set; }

    /// <summary>
    /// Whether this server may serve new requests. Disabled servers stay configured but are excluded
    /// from routing, replica pools, fallback chains and model listings. They may still be running
    /// until stopped/drained. Default true.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Why the server was disabled (dashboard/CLI note).</summary>
    [MaxLength(256)]
    public string? DisabledReason { get; set; }

    /// <summary>When the server was disabled, if it is disabled.</summary>
    public DateTime? DisabledAtUtc { get; set; }

    /// <summary>
    /// A disable request asked to stop the process. A drain service stops it once in-flight work
    /// reaches zero (or when <see cref="DrainDeadlineUtc"/> passes).
    /// </summary>
    public bool PendingStop { get; set; }

    /// <summary>Latest time by which a pending drain must force-stop the server.</summary>
    public DateTime? DrainDeadlineUtc { get; set; }

    /// <summary>
    /// Routing priority among servers that can serve the same model. Lower numbers win, so a
    /// stronger node can be preferred and a weaker one used only as overflow/fallback. Ties are
    /// broken by current load and then round-robin. Default 0.
    /// </summary>
    public int Priority { get; set; }

    /// <summary>
    /// The remote agent whose machine runs this server's backend, or null for this router's own
    /// machine. Fixed at creation — install folders and model paths are paths on that machine.
    /// </summary>
    public Guid? AgentId { get; set; }

    /// <summary>Navigation: the remote agent hosting this server, if any.</summary>
    [ForeignKey(nameof(AgentId))]
    public RemoteAgent? Agent { get; set; }

    /// <summary>
    /// Whether an auto-restart is currently in progress (prevents concurrent restart attempts).
    /// </summary>
    [NotMapped]
    public bool IsAutoRestarting { get; set; }

    /// <summary>
    /// Navigation: presets belonging to this server instance.
    /// </summary>
    [ForeignKey(nameof(ModelPreset.ServerInstanceId))]
    public ICollection<ModelPreset> Presets { get; set; } = new List<ModelPreset>();

    /// <summary>
    /// Navigation: the currently active preset.
    /// </summary>
    [ForeignKey(nameof(ActivePresetId))]
    public ModelPreset? ActivePreset { get; set; }

    /// <summary>
    /// Navigation: engine-specific configuration for this server instance.
    /// </summary>
    public BackendConfig? Config { get; set; }

    /// <summary>
    /// Navigation: log entries for this server instance.
    /// </summary>
    [ForeignKey(nameof(ServerLog.ServerInstanceId))]
    public ICollection<ServerLog> Logs { get; set; } = new List<ServerLog>();
}
