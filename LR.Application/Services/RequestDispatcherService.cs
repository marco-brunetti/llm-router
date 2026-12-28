using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>
/// Background service that dispatches queued inference requests to available servers.
/// Runs periodically and processes pending queue items when servers are free.
/// </summary>
public class RequestDispatcherService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRequestQueueService _queue;
    private readonly IServerConcurrencyLimiter _limiter;
    private readonly GatewaySettings _settings;
    private readonly ILogger<RequestDispatcherService> _logger;

    public RequestDispatcherService(
        IServiceScopeFactory scopeFactory,
        IRequestQueueService queue,
        IServerConcurrencyLimiter limiter,
        GatewaySettings settings,
        ILogger<RequestDispatcherService> logger)
    {
        _scopeFactory = scopeFactory;
        _queue = queue;
        _limiter = limiter;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Skip the DB query entirely if there's nothing to dispatch.
                // This avoids flooding SQLite with queries when idle (the loop runs every 50ms).
                if (!_queue.HasPendingRequests)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), stoppingToken);
                    continue;
                }

                using var scope = _scopeFactory.CreateScope();
                var serverManager = scope.ServiceProvider.GetRequiredService<IServerManager>();
                var presetManager = scope.ServiceProvider.GetRequiredService<IPresetManager>();
                var engines = scope.ServiceProvider.GetRequiredService<IEngineCatalog>();

                // Get all running healthy servers
                var instances = await serverManager.GetAllInstancesAsync();
                var availableServers = instances
                    .Where(s => s.IsEnabled && s.Status == ServerStatus.Running && s.IsHealthy)
                    .ToList();

                foreach (var server in availableServers)
                {
                    // Only dispatch a queued request to a server that's actually running the
                    // model it asked for (or, for requests with no resolvable model, any server).
                    // Otherwise a request for model B could be silently answered by a server
                    // currently running model A.
                    // An image server never takes a chat request (or the reverse), even an unresolved one.
                    var modality = engines.ModalityOf(server.Engine);

                    if (serverManager.GetProvider(server.Id) is not IServerCapacityProvider)
                    {
                        // Engines that don't report slot capacity manage their own parallelism —
                        // pass through unbounded (one dequeue per tick, as before).
                        if (_queue.TryDequeueMatching(server.ActivePresetId, out var item, modality))
                        {
                            Admit(server, item.Tcs, ServerConcurrencyLimiter.NoopLease);
                        }
                        continue;
                    }

                    // Context-aware queuing: while the server's KV cache is (almost) full and it
                    // has work in flight, leave its queued requests where they are for now.
                    if (LlamaSlotCapacity.ShouldHoldForContext(
                            serverManager.GetProvider(server.Id), _settings, _limiter.InFlight(server.Id)))
                        continue;

                    // Drain as many queued requests as the server has free parallel-request slots.
                    int capacity = ResolveLlamaCapacity(server, serverManager, presetManager);
                    bool dequeued = false;
                    while (_limiter.TryAcquire(server.Id, capacity) is { } lease)
                    {
                        if (_queue.TryDequeueMatching(server.ActivePresetId, out var item, modality))
                        {
                            Admit(server, item.Tcs, lease);
                            dequeued = true;
                        }
                        else
                        {
                            lease.Dispose();
                            break;
                        }
                    }

                    // A request queued for a different preset on this same server (e.g. it
                    // arrived while the server was still starting the previous preset, or while
                    // the previous preset was busy) will never match this server's active preset.
                    // Once the server is idle, swap it to that queued request's preset instead
                    // of leaving the request to hit the queue timeout.
                    if (!dequeued && _limiter.InFlight(server.Id) == 0)
                    {
                        var targetPresetId = QueuedPresetSwap.FindPresetForServer(
                            server, modality, _queue.GetPendingRequests(), presetManager.GetById);
                        if (targetPresetId is Guid targetId && presetManager.GetById(targetId) is { } target)
                        {
                            try
                            {
                                _logger.LogInformation(
                                    "Swapping idle server {Server} to queued preset {Preset} ({Model}).",
                                    server.Name, target.Id, target.Name);
                                await serverManager.RestartWithPresetAsync(server.Id, target.Id, stoppingToken);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger.LogWarning(ex,
                                    "Could not swap server {Server} to queued preset {Preset}.",
                                    server.Name, target.Name);
                                _queue.FailPendingForPreset(target.Id,
                                    $"Server '{server.Name}' could not start queued model '{target.Name}': {ex.Message}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Log but don't crash the dispatcher
                _logger.LogError(ex, "Request dispatcher loop iteration failed; continuing.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), stoppingToken);
        }
    }

    /// <summary>
    /// Resolves how many requests may be in flight against a llama.cpp server at once: the
    /// server's own reported slot count if known, else the active preset's Parallel (when
    /// positive), else the configured default.
    /// </summary>
    private int ResolveLlamaCapacity(ServerInstance server, IServerManager serverManager, IPresetManager presetManager)
    {
        var preset = server.ActivePresetId is Guid pid ? presetManager.GetById(pid) : null;
        return LlamaSlotCapacity.Resolve(serverManager.GetProvider(server.Id), preset, _settings.DefaultParallelSlots);
    }

    /// <summary>
    /// Hand the admitted server + reserved slot to the waiting handler. The handler performs the
    /// provider call and owns the lease; the dispatcher does not send the request itself.
    /// </summary>
    private static void Admit(ServerInstance server, TaskCompletionSource<QueueLease> tcs, IDisposable slotLease)
    {
        var lease = new QueueLease
        {
            Server = server,
            PresetId = server.ActivePresetId,
            SlotLease = slotLease,
        };

        if (!tcs.TrySetResult(lease))
            lease.Dispose(); // caller timed out/cancelled
    }
}
