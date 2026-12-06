using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using System.Globalization;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Pages;

public class DashboardModel : PageModel
{
    private readonly IServerManager _serverManager;
    private readonly IStatisticsService _stats;
    private readonly IApiRequestLogger _requestLogger;
    private readonly LRDbContext _context;
    private readonly IServerConcurrencyLimiter _concurrencyLimiter;
    private readonly GatewaySettings _settings;

    public IReadOnlyList<ServerInstance> Servers { get; set; } = new List<ServerInstance>();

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
        GatewaySettings settings)
    {
        _serverManager = serverManager;
        _stats = stats;
        _requestLogger = requestLogger;
        _context = context;
        _concurrencyLimiter = concurrencyLimiter;
        _settings = settings;
    }

    public async Task OnGetAsync()
    {
        Servers = _serverManager.GetAllInstances();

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
}
