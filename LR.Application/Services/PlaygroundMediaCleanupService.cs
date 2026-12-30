using LR.Application.Services;

namespace LR.Application.Services;

/// <summary>
/// Runs <see cref="PlaygroundMediaStore.Cleanup"/> once at startup and hourly afterward so
/// expired generated media is reclaimed even if no new media is saved.
/// </summary>
public sealed class PlaygroundMediaCleanupService : BackgroundService
{
    private readonly PlaygroundMediaStore _store;
    private readonly ILogger<PlaygroundMediaCleanupService> _logger;

    public PlaygroundMediaCleanupService(PlaygroundMediaStore store, ILogger<PlaygroundMediaCleanupService> logger)
    {
        _store = store;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _store.Cleanup(force: true);
            _logger.LogInformation("Playground media cleanup started (retention {Days}d, cap {Gb:F1} GiB)",
                _store.Retention.TotalDays, _store.MaxBytes / (1024.0 * 1024 * 1024));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initial Playground media cleanup failed");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { _store.Cleanup(force: true); }
                catch (Exception ex) { _logger.LogDebug(ex, "Playground media cleanup failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
