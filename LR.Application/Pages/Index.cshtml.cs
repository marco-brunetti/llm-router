using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using System.Globalization;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Application.Agents;

namespace LR.Application.Pages;

public class DashboardModel : PageModel
{
    private readonly IServerManager _serverManager;
    private readonly IStatisticsService _stats;
    private readonly IApiRequestLogger _requestLogger;
    private readonly LRDbContext _context;
    private readonly IServerConcurrencyLimiter _concurrencyLimiter;
    private readonly ILiveSpeedTracker _liveSpeeds;
    private readonly GatewaySettings _settings;
    private readonly AgentConnectionManager _connections;

    public IReadOnlyList<ServerInstance> Servers { get; set; } = new List<ServerInstance>();

    /// <summary>Names of the remote agents servers run on, by agent id.</summary>
    public Dictionary<Guid, string> AgentNames { get; set; } = new();

    /// <summary>Effective online/offline/moving/standby state per remote agent.</summary>
    public Dictionary<Guid, AgentUiState> AgentStates { get; set; } = new();

    /// <summary>Agents whose authenticated direct-takeover endpoint this main has learned.</summary>
    public HashSet<Guid> DirectTakeoverAgents { get; set; } = new();

    /// <summary>
    /// Name of each server's active preset, keyed by preset ID — <see cref="IServerManager.GetAllInstances"/>
    /// doesn't populate the ActivePreset navigation, so this is fetched separately for display.
    /// </summary>
    public Dictionary<Guid, string> ActivePresetNames { get; set; } = new();

    /// <summary>
    /// Initial live slot usage per server id: (in-flight requests, parallel-slot capacity).
    /// Only llama.cpp servers that are running get an entry; the UI then keeps these current
    /// over SignalR (<c>ReceiveServerLoad</c>).
    /// </summary>
    public Dictionary<Guid, (int InFlight, int MaxSlots)> ServerSlots { get; set; } = new();

    /// <summary>
    /// Initial live context (KV-cache) usage per server id: (percent 0–100, token count).
    /// Only populated for running llama.cpp servers whose <c>/metrics</c> has been read; the UI
    /// then keeps it current over SignalR (<c>ReceiveServerLoad</c>).
    /// </summary>
    public Dictionary<Guid, (int Percent, int Tokens)> ServerContextUsage { get; set; } = new();

    /// <summary>
    /// Last completed request's throughput per server id: (prompt-processing tok/s,
    /// generation tok/s, when that request finished). Only populated when the newest
    /// <c>ModelStatistics</c> row for the server's <b>active preset</b> has timing data — a
    /// different preset's (previous model's) numbers are never shown. The UI keeps this current
    /// over SignalR (<c>ReceiveStatUpdate</c>) and labels it "last request", not live.
    /// </summary>
    public Dictionary<Guid, (double Pp, double Tg, DateTimeOffset At)> ServerSpeeds { get; set; } = new();

    /// <summary>
    /// Live (and last completed) throughput from the in-memory tracker, keyed by server id. Only
    /// running servers get an entry and only when the tracker has usable state for the server's
    /// active preset. The UI prefers these values and falls back to <see cref="ServerSpeeds"/>
    /// (the Phase 1 database lookup) when the tracker is empty — e.g. right after a router restart.
    /// </summary>
    public Dictionary<Guid, LiveSpeedView> ServerLiveSpeeds { get; set; } = new();

    // 24h activity summary for the stat tiles
    public long TotalRequests24h { get; set; }
    public long TotalTokens24h { get; set; }
    public double AvgLatencyMs24h { get; set; }

    public IReadOnlyList<ApiRequestLog> RecentRequests { get; set; } = new List<ApiRequestLog>();

    public DashboardModel(
        IServerManager serverManager,
        IStatisticsService stats,
        IApiRequestLogger requestLogger,
        LRDbContext context,
        IServerConcurrencyLimiter concurrencyLimiter,
        ILiveSpeedTracker liveSpeeds,
        GatewaySettings settings,
        AgentConnectionManager connections)
    {
        _serverManager = serverManager;
        _stats = stats;
        _requestLogger = requestLogger;
        _context = context;
        _concurrencyLimiter = concurrencyLimiter;
        _liveSpeeds = liveSpeeds;
        _settings = settings;
        _connections = connections;
    }

    public bool IsNodeAvailable(Guid? agentId) =>
        agentId is null || (AgentStates.TryGetValue(agentId.Value, out var state) && state.Available);

    public AgentUiState? NodeState(Guid? agentId) =>
        agentId is { } id && AgentStates.TryGetValue(id, out var state) ? state : null;

    public bool CanDirectTakeover(Guid? agentId) =>
        agentId is { } id && DirectTakeoverAgents.Contains(id);

    public async Task OnGetAsync()
    {
        Servers = _serverManager.GetAllInstances();
        var agents = await _context.RemoteAgents.AsNoTracking().ToListAsync();
        AgentNames = agents.ToDictionary(a => a.Id, a => a.Name);
        AgentStates = agents.ToDictionary(a => a.Id, a => AgentUiState.From(a, _connections.IsAgentOnline(a.Id)));
        DirectTakeoverAgents = agents
            .Where(a => a.DirectPort is > 0 && !string.IsNullOrWhiteSpace(a.DirectToken))
            .Select(a => a.Id)
            .ToHashSet();

        var activePresetIds = Servers
            .Where(s => s.ActivePresetId.HasValue)
            .Select(s => s.ActivePresetId!.Value)
            .Distinct()
            .ToList();
        Dictionary<Guid, ModelPreset> activePresets = new();
        if (activePresetIds.Count > 0)
        {
            activePresets = await _context.ModelPresets
                .Where(p => activePresetIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p);
            ActivePresetNames = activePresets.ToDictionary(kv => kv.Key, kv => kv.Value.Name);
        }

        // Last completed request's PP/TG for each running server's active preset. One indexed
        // lookup per active preset; no polling — the page is rendered once and SignalR updates it.
        if (activePresetIds.Count > 0)
        {
            var latestByPreset = await _stats.GetLatestByPresetAsync(activePresetIds);
            foreach (var server in Servers.Where(s => s.Status == ServerStatus.Running))
            {
                if (server.ActivePresetId is not Guid presetId
                    || !latestByPreset.TryGetValue(presetId, out var stat))
                    continue;

                // PromptTokensPerSec already applies the backend-reported-then-formula rule;
                // GenTokensPerSec is GeneratedTokenCount / GenerationMs. A row with neither
                // (an old or partial entry) has nothing useful to show.
                double pp = stat.PromptTokensPerSec;
                double tg = stat.GenTokensPerSec;
                if (pp <= 0 && tg <= 0)
                    continue;

                ServerSpeeds[server.Id] = (pp, tg, stat.Timestamp);
            }
        }

        // Seed live values from the in-memory tracker (one snapshot for the whole page). The
        // tracker only holds last-completed values for the preset that produced them, so a
        // switched preset starts empty; the Razor markup then falls back to ServerSpeeds above.
        var speedSnapshot = _liveSpeeds.Snapshot();
        var speedNow = DateTimeOffset.UtcNow;
        foreach (var server in Servers.Where(s => s.Status == ServerStatus.Running))
        {
            speedSnapshot.TryGetValue(server.Id, out var snapshot);
            var view = LiveSpeedView.From(snapshot, server.ActivePresetId, speedNow);
            if (view != LiveSpeedView.Empty)
                ServerLiveSpeeds[server.Id] = view;
        }

        foreach (var s in Servers.Where(s => s.Status == ServerStatus.Running))
        {
            var provider = _serverManager.GetProvider(s.Id);
            if (provider is not IServerCapacityProvider)
                continue;

            var preset = s.ActivePresetId is Guid pid && activePresets.TryGetValue(pid, out var p) ? p : null;
            var maxSlots = LlamaSlotCapacity.Resolve(provider, preset, _settings.DefaultParallelSlots);
            ServerSlots[s.Id] = (_concurrencyLimiter.InFlight(s.Id), maxSlots);

            if ((provider as IServerCapacityProvider)?.RuntimeUsage is { BusiestSlotUsageRatio: double ratio } usage)
                ServerContextUsage[s.Id] = (Math.Clamp((int)Math.Round(ratio * 100.0), 0, 100), usage.UsedTokens ?? 0);
        }

        var from = DateTimeOffset.UtcNow.AddDays(-1);
        TotalRequests24h = await _stats.GetTotalRequestCountAsync(from: from);
        TotalTokens24h = await _stats.GetTotalTokensProcessedAsync(from: from);
        AvgLatencyMs24h = await _stats.GetAvgTotalLatencyAsync(from: from);

        var (logs, _) = await _requestLogger.GetRecentLogsAsync(6, from: from);
        RecentRequests = logs;
    }

    /// <summary>
    /// Formats prompt-processing throughput: whole numbers with a thousands separator at 100+
    /// tok/s (the usual prefill range), one decimal below that. Returns an em dash when unknown.
    /// </summary>
    public static string FormatPromptSpeed(double tokensPerSec) =>
        tokensPerSec <= 0
            ? "—"
            : tokensPerSec >= 100
                ? tokensPerSec.ToString("N0", CultureInfo.InvariantCulture)
                : tokensPerSec.ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>
    /// Formats generation throughput with one decimal; returns an em dash when unknown.
    /// </summary>
    public static string FormatGenSpeed(double tokensPerSec) =>
        tokensPerSec <= 0 ? "—" : tokensPerSec.ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>
    /// Human age of the last completed request ("just now", "12 s ago", "3 m ago", …).
    /// Rendered once server-side; the SignalR handler resets it to "just now" on a new stat.
    /// </summary>
    public static string FormatSpeedAge(DateTimeOffset at)
    {
        var elapsed = DateTimeOffset.UtcNow - at;
        if (elapsed < TimeSpan.FromSeconds(5)) return "just now";
        if (elapsed < TimeSpan.FromMinutes(1)) return $"{(int)elapsed.TotalSeconds} s ago";
        if (elapsed < TimeSpan.FromHours(1)) return $"{(int)elapsed.TotalMinutes} m ago";
        if (elapsed < TimeSpan.FromDays(1)) return $"{(int)elapsed.TotalHours} h ago";
        return $"{(int)elapsed.TotalDays} d ago";
    }

    /// <summary>
    /// Age of the last completed request prefixed with "last:" so it cannot be mistaken for the
    /// current request's elapsed time while the card is in a live phase. Returns an em dash when
    /// no completed request is known.
    /// </summary>
    public static string FormatLastAge(DateTimeOffset? at) =>
        at is { } value ? $"last: {FormatSpeedAge(value)}" : "—";

    /// <summary>
    /// Elapsed time of the current prefill phase ("12 s", "&lt;1 s", "2 m 5 s"). The tracker does
    /// not expose a live prompt-processing rate while prefilling, so this is the value to show.
    /// </summary>
    public static string FormatPrefillElapsed(int? elapsedMs)
    {
        if (elapsedMs is not int ms || ms < 1000)
            return "<1 s";

        var seconds = (int)Math.Round(ms / 1000.0);
        if (seconds < 60)
            return $"{seconds} s";
        if (seconds < 3600)
            return $"{seconds / 60} m {seconds % 60} s";
        return $"{seconds / 3600} h {seconds % 3600 / 60} m";
    }
}
