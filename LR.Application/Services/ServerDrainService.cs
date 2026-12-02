using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using LR.Core.Data;
using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>
/// Stops disabled servers after their in-flight work drains (or the drain deadline passes).
/// </summary>
public sealed class ServerDrainService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServerDrainService> _logger;

    public ServerDrainService(IServiceScopeFactory scopeFactory, ILogger<ServerDrainService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
                var lifecycle = scope.ServiceProvider.GetRequiredService<ServerLifecycleService>();
                var ids = db.ServerInstances
                    .Where(s => !s.IsEnabled && s.PendingStop)
                    .Select(s => s.Id)
                    .ToList();

                foreach (var id in ids)
                    await lifecycle.StopIfDrainedAsync(id, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Server drain check failed; continuing.");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (TaskCanceledException) { }
        }
    }
}
