using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Background service that periodically purges old request logs and node telemetry samples
/// based on their retention policies. Runs every hour.
/// </summary>
public class RetentionCleanupService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<RetentionCleanupService> _log;
    private readonly GatewaySettings _settings;

    public RetentionCleanupService(
        IServiceProvider serviceProvider,
        ILogger<RetentionCleanupService> log,
        IOptions<GatewaySettings> settings)
    {
        _serviceProvider = serviceProvider;
        _log = log;
        _settings = settings.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("RetentionCleanupService started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var retentionDays = _settings.RequestLogRetentionDays;
                var telemetryRetentionDays = _settings.NodeTelemetryRetentionDays;

                if (retentionDays <= 0 && telemetryRetentionDays <= 0)
                {
                    await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                    continue;
                }

                // Resolve scoped services within a scope in the background service
                using var scope = _serviceProvider.CreateScope();

                if (retentionDays > 0)
                {
                    var logger = scope.ServiceProvider.GetRequiredService<IApiRequestLogger>();

                    var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
                    var deleted = await logger.DeleteOlderThanAsync(cutoff);

                    if (deleted > 0)
                    {
                        _log.LogInformation("Retention cleanup: deleted {Deleted} logs older than {Cutoff}", deleted, cutoff);

                        // Request-log payloads run to ~1 MB each, so a purge frees a lot of pages.
                        // SQLite keeps them on the free list (the file never shrinks on its own) and
                        // leaves them interleaved with live rows, which slows every subsequent scan.
                        // VACUUM compacts the file; it must run outside a transaction.
                        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
                        await context.Database.ExecuteSqlRawAsync("VACUUM;", stoppingToken);
                        _log.LogInformation("Retention cleanup: compacted database (VACUUM)");
                    }
                }

                if (telemetryRetentionDays > 0)
                {
                    var telemetry = scope.ServiceProvider.GetRequiredService<INodeTelemetryService>();

                    var cutoff = DateTimeOffset.UtcNow.AddDays(-telemetryRetentionDays);
                    var deleted = await telemetry.DeleteOlderThanAsync(cutoff, stoppingToken);

                    if (deleted > 0)
                        _log.LogInformation("Retention cleanup: deleted {Deleted} node telemetry samples older than {Cutoff}", deleted, cutoff);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Error during retention cleanup");
            }

            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
