using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using LR.Application.Hubs;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>
/// Broadcasts a compact per-server load snapshot (in-flight requests vs. parallel-slot capacity)
/// to the UI over <see cref="ServerHub"/> once a second, so the dashboard and server-detail pages
/// can show live slot usage without polling. Sent every tick (rather than only on change) so a
/// page that connects mid-stream gets correct state within a second — the payload is a handful
/// of small rows.
/// </summary>
public class ServerLoadBroadcastService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IServerConcurrencyLimiter _limiter;
    private readonly ILiveSpeedTracker _liveSpeeds;
    private readonly IHubContext<ServerHub> _hub;
    private readonly GatewaySettings _settings;
    private readonly ILogger<ServerLoadBroadcastService> _logger;

    public ServerLoadBroadcastService(
        IServiceScopeFactory scopeFactory,
        IServerConcurrencyLimiter limiter,
        ILiveSpeedTracker liveSpeeds,
        IHubContext<ServerHub> hub,
        GatewaySettings settings,
        ILogger<ServerLoadBroadcastService> logger)
    {
        _scopeFactory = scopeFactory;
        _limiter = limiter;
        _liveSpeeds = liveSpeeds;
        _hub = hub;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var payload = await BuildSnapshotAsync();
                if (payload.Count > 0)
                    await _hub.Clients.All.SendAsync("ReceiveServerLoad", payload, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Server load broadcast tick failed; continuing.");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (TaskCanceledException) { }
        }
    }

    private async Task<List<ServerLoadDto>> BuildSnapshotAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var serverManager = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var presetManager = scope.ServiceProvider.GetRequiredService<IPresetManager>();

        var instances = await serverManager.GetAllInstancesAsync();
        var inFlight = _limiter.Snapshot();
        // One snapshot for the whole tick: the tracker is a singleton and never touches the DB.
        var speedSnapshot = _liveSpeeds.Snapshot();
        var now = DateTimeOffset.UtcNow;

        var list = new List<ServerLoadDto>(instances.Count);
        foreach (var s in instances)
        {
            inFlight.TryGetValue(s.Id, out var busy);

            int maxSlots = 0;
            int kvUsagePct = -1;
            int kvTokens = 0;
            var running = s.Status == ServerStatus.Running;
            var provider = running ? serverManager.GetProvider(s.Id) : null;
            if (provider is IServerCapacityProvider capacity)
            {
                var preset = s.ActivePresetId is Guid pid ? presetManager.GetById(pid) : null;
                maxSlots = LlamaSlotCapacity.Resolve(provider, preset, _settings.DefaultParallelSlots);

                // Refresh and read the server's live context (KV-cache) usage from /slots (best-effort).
                await capacity.RefreshRuntimeUsageAsync(CancellationToken.None);
                if (capacity.RuntimeUsage is { } usage)
                {
                    if (usage.BusiestSlotUsageRatio is double ratio)
                        kvUsagePct = Math.Clamp((int)Math.Round(ratio * 100.0), 0, 100);
                    kvTokens = usage.UsedTokens ?? 0;

                    // Engines that publish their own current-request prefill rate (PolyStrata)
                    // update the live PP while a request is actually processing; when the slots
                    // say idle, report null so the dashboard falls back to the last completed PP.
                    bool processing = (usage.BusySlots is int slots && slots > 0) || busy > 0;
                    double? enginePrefill = usage.PrefillTokensPerSecond is double enginePp && enginePp > 0
                        ? enginePp
                        : null;
                    _liveSpeeds.ReportPromptTokensPerSecond(s.Id, processing ? enginePrefill : null);
                }
            }

            speedSnapshot.TryGetValue(s.Id, out var serverSpeed);
            var view = LiveSpeedView.From(serverSpeed, s.ActivePresetId, now, running);

            list.Add(new ServerLoadDto(
                s.Id, s.Status.ToString(), s.IsHealthy, s.Engine.ToString(), busy, maxSlots, kvUsagePct, kvTokens,
                s.ActivePresetId, view.Phase.ToString(), view.PpTps, view.GenTps, view.PrefillElapsedMs,
                view.LastPpTps, view.LastGenTps, view.LastCompletedAt));
        }

        return list;
    }

    // Extra throughput fields are additive: Features/Servers/Detail.cshtml ignores the ones it
    // does not read, so the existing slot/context handler keeps working unchanged.
    private readonly record struct ServerLoadDto(
        Guid id, string status, bool healthy, string engine, int inFlight, int maxSlots, int kvUsagePct, int kvTokens,
        Guid? presetId, string phase, double? ppTps, double? genTps, int? prefillElapsedMs,
        double? lastPpTps, double? lastGenTps, DateTimeOffset? lastCompletedAt);
}
