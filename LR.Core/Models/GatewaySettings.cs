namespace LR.Core.Models;

/// <summary>
/// Configuration for the API gateway that exposes protocol-compatible endpoints.
/// </summary>
public class GatewaySettings
{
    /// <summary>
    /// The port the admin web UI (dashboard, Razor pages, SignalR hubs) listens on. Default: 8080.
    /// </summary>
    public int Port { get; set; } = 8080;

    /// <summary>
    /// The port the protocol-compatible routing endpoints (/v1/*, Ollama /api/*) listen on.
    /// When 0 (default), routing endpoints are served on <see cref="Port"/> alongside the admin UI,
    /// preserving single-port behavior. Set to a distinct value to expose routing traffic on its own
    /// port without also exposing the admin UI on it.
    /// </summary>
    public int RoutingPort { get; set; } = 0;

    /// <summary>
    /// Which protocol endpoints to enable. If empty, all protocols are enabled.
    /// Values: "OpenAI", "Claude", "Ollama" (case-insensitive).
    /// </summary>
    public ApiProtocol[] EnabledProtocols { get; set; } = Array.Empty<ApiProtocol>();

    /// <summary>
    /// Maximum number of requests that can be queued when all servers are busy.
    /// Default: 100. Set to -1 for unlimited.
    /// </summary>
    public int MaxQueueSize { get; set; } = 100;

    /// <summary>
    /// How long a request can wait in the queue before timing out (in seconds).
    /// Default: 300 (5 minutes). Set to -1 for no timeout.
    /// </summary>
    public int QueueTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// How many requests the router will send to a single llama.cpp server concurrently when
    /// the server's real slot count is not yet known and its preset does not set
    /// <see cref="ModelPreset.Parallel"/> to a positive value. Mirrors llama.cpp's automatic
    /// <c>-np</c>. Additional requests wait in the queue. Default: 4.
    /// </summary>
    public int DefaultParallelSlots { get; set; } = 4;

    /// <summary>
    /// When enabled, the router holds a new request in the queue — even if a parallel slot is
    /// free — while the target llama.cpp server's KV-cache usage is at or above
    /// <see cref="ContextUsageQueueThresholdPercent"/> and it already has at least one request
    /// in flight. This lets in-flight work finish and free context before more is admitted.
    /// Off by default (unchanged behaviour). Requires the server's <c>/metrics</c> endpoint,
    /// which the router always enables.
    /// </summary>
    public bool ContextAwareQueuing { get; set; } = false;

    /// <summary>
    /// KV-cache usage percentage (0–100) at or above which <see cref="ContextAwareQueuing"/>
    /// holds new requests. Default: 90.
    /// </summary>
    public int ContextUsageQueueThresholdPercent { get; set; } = 90;

    // ── Request logging settings ─────────────────────────────────────

    /// <summary>
    /// Whether to log API requests. When disabled, logging is a no-op (zero overhead).
    /// Default: true.
    /// </summary>
    public bool EnableRequestLogging { get; set; } = true;

    /// <summary>
    /// Whether to store full payloads in the database.
    /// When false, backend responses and outgoing payloads are summarized/truncated for privacy and storage efficiency.
    /// Default: false.
    /// </summary>
    public bool LogFullPayloads { get; set; } = false;

    /// <summary>
    /// How many days to keep request log entries. Logs older than this will be automatically purged.
    /// Default: 7.
    /// </summary>
    public int RequestLogRetentionDays { get; set; } = 7;

    // ── Memory admission guard ───────────────────────────────────────

    /// <summary>
    /// How the router enforces memory-group device and node host-RAM budgets on a start/restart.
    /// <list type="bullet">
    /// <item><c>Off</c>: legacy eviction only; no budget warning/rejection and no reserve.</item>
    /// <item><c>Warn</c> (default): evict least-recently-used idle servers, then log a warning when
    /// the device/host budget is still exceeded and start anyway (unchanged live behavior).</item>
    /// <item><c>Enforce</c>: same eviction, but refuse the start with
    /// <see cref="LR.Core.Services.MemoryBudgetExceededException"/> when the device or host budget
    /// would still be exceeded.</item>
    /// </list>
    /// </summary>
    public MemoryGuardMode MemoryGuardMode { get; set; } = MemoryGuardMode.Warn;

    /// <summary>
    /// Device-memory headroom reserved inside each memory group's budget in Warn/Enforce mode
    /// (MiB). Default: 512.
    /// </summary>
    public int MemoryGuardDeviceReserveMb { get; set; } = 512;

    /// <summary>
    /// Host-RAM headroom kept free on a node when checking its host budget (MiB). Default: 4096
    /// (e.g. leave room for the OS, SSHFS and page cache on a 0-swap node).
    /// </summary>
    public int MemoryGuardHostReserveMb { get; set; } = 4096;

    /// <summary>
    /// Maximum age of node telemetry / per-server memory measurements used by the admission
    /// guard; older readings are ignored and the guard falls back to estimates. Default: 30.
    /// </summary>
    public int MemoryGuardTelemetryMaxAgeSeconds { get; set; } = 30;

    // ── Node telemetry settings ──────────────────────────────────────

    /// <summary>
    /// How often the router records a remote agent node's telemetry (CPU, memory, GPU) in seconds.
    /// Default: 5.
    /// </summary>
    public int NodeTelemetryIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// How many days to keep node telemetry samples. Samples older than this are purged hourly.
    /// Default: 14. Set to 0 or less to keep samples indefinitely.
    /// </summary>
    public int NodeTelemetryRetentionDays { get; set; } = 14;

    // ── Backend timeout settings ─────────────────────────────────────

    /// <summary>
    /// Timeout for backend (inference server) requests in seconds.
    /// This is independent of the client connection — if the client disconnects,
    /// the backend call continues until this timeout or completion.
    /// Default: 300 (5 minutes). Set to -1 for no timeout.
    /// </summary>
    public int BackendTimeoutSeconds { get; set; } = 300;

    // ── Realtime WebSocket (/v1/realtime) ────────────────────────────

    /// <summary>
    /// Maximum lifetime of one <c>/v1/realtime</c> WebSocket session in seconds. When reached the
    /// proxy closes both sides cleanly. Default: 3600 (1 hour). 0 or below disables the cap.
    /// </summary>
    public int RealtimeMaxSessionSeconds { get; set; } = 3600;

    /// <summary>
    /// Close a <c>/v1/realtime</c> session after this many seconds without any client or backend
    /// frame. Default: 300 (5 minutes). 0 or below disables the idle timeout.
    /// </summary>
    public int RealtimeIdleTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// How long the router waits for the backend's <c>/v1/realtime</c> WebSocket handshake.
    /// Default: 30 seconds. 0 or below waits indefinitely.
    /// </summary>
    public int RealtimeConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Extra browser origins allowed to open <c>/v1/realtime</c> WebSockets (e.g.
    /// <c>http://192.168.50.20:3000</c>). Same-host and loopback origins are always allowed;
    /// requests without an <c>Origin</c> header (native clients) are not restricted.
    /// </summary>
    public string[] RealtimeAllowedOrigins { get; set; } = Array.Empty<string>();

    // ── API key authentication ───────────────────────────────────────

    /// <summary>
    /// Whether protocol endpoints require a valid API key (Authorization: Bearer or x-api-key).
    /// When disabled, all requests pass through unauthenticated regardless of configured keys.
    /// Default: false.
    /// </summary>
    public bool RequireApiKey { get; set; } = false;
}
