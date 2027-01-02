using System.Diagnostics;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Manages the lifecycle of inference server instances.
/// Coordinates with IBackendProvider for process control and IPresetManager for model switching.
/// Uses EF Core for persistence; runtime provider references are kept in-memory.
/// </summary>
public class ServerManager : IServerManager
{
    private readonly LRDbContext _context;
    private readonly IBackendProviderFactory _providerFactory;
    private readonly ProviderRegistry _registry;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISignalRProgressPublisher _progressPublisher;
    private readonly IServerConcurrencyLimiter _limiter;
    private readonly ServerLifecycleGate _lifecycleGate;
    private readonly IRequestQueueService _requestQueue;
    private readonly GatewaySettings _settings;
    private readonly RouterMetrics? _metrics;

    public ServerManager(
        LRDbContext context,
        IBackendProviderFactory providerFactory,
        ProviderRegistry registry,
        IServiceScopeFactory scopeFactory,
        ISignalRProgressPublisher progressPublisher,
        IServerConcurrencyLimiter limiter,
        ServerLifecycleGate lifecycleGate,
        IRequestQueueService requestQueue,
        GatewaySettings? settings = null,
        RouterMetrics? metrics = null)
    {
        _context = context;
        _providerFactory = providerFactory;
        _registry = registry;
        _scopeFactory = scopeFactory;
        _progressPublisher = progressPublisher;
        _limiter = limiter;
        _lifecycleGate = lifecycleGate;
        _requestQueue = requestQueue;
        _settings = settings ?? new GatewaySettings();
        _metrics = metrics;
    }

    public async Task<ServerInstance> CreateInstanceAsync(string name, ServerEngine engine, BackendConfigData configData, int? port = null, int priority = 0)
    {
        var instance = new ServerInstance
        {
            Name = name,
            Engine = engine,
            Status = ServerStatus.Idle,
            Port = port ?? await GetNextAvailablePort(),
            AgentId = configData.AgentId,
            Priority = priority,
        };

        // Create the backend config entity alongside the server instance
        instance.Config = new BackendConfig
        {
            InstallFolderPath = configData.InstallFolderPath,
            CompanionAppPath = configData.CompanionAppPath,
            EnvironmentSetupCommand = configData.EnvironmentSetupCommand,
            EngineBuildId = configData.EngineBuildId,
        };

        _context.ServerInstances.Add(instance);
        await _context.SaveChangesAsync();

        // Create the backend provider for this instance (runtime-only, not persisted)
        var provider = _providerFactory.Create(engine);
        if (provider is not null)
        {
            // Configure the provider with backend-specific settings
            provider.Configure(instance.Config is not null ? await ResolveConfigDataAsync(instance.Config) : configData);

            // Set server instance reference so provider can log to DB and detect crashes
            provider.SetServerInstance(instance);

            _registry.Register(instance.Id, provider);
        }

        return instance;
    }

    public async Task<bool> StartAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await _context.ServerInstances
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == instanceId)
            ?? throw new KeyNotFoundException($"Server instance {instanceId} not found.");

        if (instance.Status == ServerStatus.Running)
            return true;

        return await StartOrRestartAsync(instance, isRestart: false, cancellationToken);
    }

    /// <summary>
    /// Shared implementation behind <see cref="StartAsync"/> and the live-swap path of
    /// <see cref="RestartWithPresetAsync"/>. When <paramref name="isRestart"/> is true, the
    /// provider's <see cref="IBackendProvider.RestartProcessAsync"/> is used instead of
    /// <see cref="IBackendProvider.StartProcessAsync"/> — for wrapper-backed providers this
    /// swaps the model on the already-connected wrapper without disturbing companion/support
    /// processes, instead of tearing everything down first.
    /// </summary>
    private async Task<bool> StartOrRestartAsync(ServerInstance instance, bool isRestart, CancellationToken cancellationToken)
    {
        // Serialize start/restart per server and re-read state under the gate. Concurrent cold
        // requests must not launch two processes for the same port.
        using var lifecycle = await _lifecycleGate.AcquireAsync(instance.Id, cancellationToken);

        var fresh = await _context.ServerInstances
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == instance.Id, cancellationToken);
        if (fresh is null)
            throw new KeyNotFoundException($"Server instance {instance.Id} not found.");

        if (!fresh.IsEnabled)
            throw new InvalidOperationException($"Server '{fresh.Name}' is disabled for inference — enable it first.");

        if (!isRestart && fresh.Status == ServerStatus.Running)
            return true;
        if (fresh.Status is ServerStatus.Starting or ServerStatus.Reconnecting)
            return true;
        if (fresh.Status == ServerStatus.Stopping)
            return false;

        instance = fresh;
        var provider = GetOrCreateProvider(instance);

        // A server on a remote agent can only start while that agent is connected and enabled.
        if (instance.AgentId is { } agentId)
        {
            var agent = await _context.RemoteAgents.FindAsync([agentId], cancellationToken)
                ?? throw new InvalidOperationException("The agent this server runs on no longer exists.");
            if (!agent.IsEnabled)
                throw new InvalidOperationException($"Agent '{agent.Name}' is disabled — enable it on the Agents page first.");
            using var connectorScope = _scopeFactory.CreateScope();
            var connector = connectorScope.ServiceProvider.GetService<IRemoteWrapperConnector>();
            if (connector is null || !connector.IsAgentOnline(agentId))
            {
                var target = agent.HandoffTargetName ?? agent.HandoffTargetUrl ?? "another router";
                var reason = agent.HandoffCompletedAt is not null
                    ? $"Agent '{agent.Name}' is on standby (moved to {target})."
                    : agent.HandoffStartedAt is not null
                        ? $"Agent '{agent.Name}' is moving to {target}."
                        : $"Agent '{agent.Name}' is offline.";
                throw new InvalidOperationException(reason);
            }
            if (string.IsNullOrWhiteSpace(agent.EffectiveHost))
                throw new InvalidOperationException($"Agent '{agent.Name}' has no address to reach its servers on — set a host on its page.");
        }

        // Re-configure the provider with the latest config from the database
        // in case it was updated while the server was stopped
        BackendConfigData? resolvedConfig = null;
        if (instance.Config is not null)
        {
            resolvedConfig = await ResolveConfigDataAsync(instance.Config);
            provider.Configure(resolvedConfig);
        }
        var urlHost = resolvedConfig?.AgentId is not null && !string.IsNullOrWhiteSpace(resolvedConfig.RemoteHost)
            ? resolvedConfig.RemoteHost
            : "localhost";

        ModelPreset? preset = null;
        if (instance.ActivePresetId.HasValue)
        {
            preset = await _context.ModelPresets.FindAsync(instance.ActivePresetId.Value);
        }

        // Validate that we have a valid preset with a model path before starting
        if (preset is null || string.IsNullOrWhiteSpace(preset.ModelPath))
        {
            instance.Status = ServerStatus.Error;
            instance.IsHealthy = false;
            await _context.SaveChangesAsync();
            await NotifyStartupFailureAsync(instance.Id, instance.ActivePresetId,
                $"Server '{instance.Name}' cannot start: no valid model path is configured.");
            throw new InvalidOperationException(
                "Cannot start server without a valid model path. Please set an active preset with a ModelPath first.");
        }

        // A model whose path health found unavailable is not cold-started until rescanned.
        if (!preset.IsModelAvailable)
        {
            var reason = preset.ModelUnavailableReason ?? "model path is unavailable";
            await LogLifecycleEvent(instance, ServerLogLevel.Warning,
                $"Model '{preset.Name}' is unavailable on '{instance.Name}': {reason}");
            throw new ModelUnavailableException(preset.Name,
                $"Model '{preset.Name}' is unavailable: {reason}");
        }

        // Memory group: stop least-recently-used idle servers sharing this one's device until
        // the new model fits the group's device budget and the target node's host-RAM budget.
        // The lock is held until this server is persisted as Starting, so a concurrent start in
        // the same group counts it as loaded.
        using (var room = await new MemoryGroupScheduler(_context, _limiter, settings: _settings)
            .MakeRoomAsync(instance, preset, StopAsync, cancellationToken))
        {
            foreach (var evicted in room.Evicted)
                await LogLifecycleEvent(evicted, ServerLogLevel.Info,
                    $"Unloaded server '{evicted.Name}' to make room in memory group '{instance.MemoryGroup}' for '{instance.Name}'.");

            if (!room.Fits)
            {
                var details = new List<string>();
                if (!room.DeviceFits)
                    details.Add($"device VRAM: '{preset.Name}' needs ~{ToMb(room.DeviceNeededBytes)} MB, " +
                                $"{ToMb(room.DeviceUsedBytes)} of {ToMb(room.DeviceBudgetBytes)} MB is held by busy/starting servers after unloading idle ones");
                if (!room.HostFits)
                    details.Add($"host RAM: '{preset.Name}' needs ~{ToMb(room.HostNeededBytes)} MB, " +
                                $"projected {ToMb(room.HostUsedBytes + room.HostNeededBytes)} of {ToMb(room.HostBudgetBytes)} MB " +
                                $"after unloading idle ones");
                var summary = $"Memory budget exceeded in group '{instance.MemoryGroup}': {string.Join("; ", details)}.";

                var strictAdmission = _settings.MemoryGuardMode == MemoryGuardMode.Enforce
                    || preset.AdmissionClass == ModelAdmissionClass.StrictOffload;
                if (strictAdmission)
                {
                    var rejectReason = !room.DeviceFits ? "device" : "host";
                    _metrics?.RecordMemoryAdmissionRejected(instance.Name, preset.Name, rejectReason);
                    var reason = _settings.MemoryGuardMode == MemoryGuardMode.Enforce
                        ? "memory admission guard (MemoryGuardMode=Enforce)"
                        : "strict memory admission (AdmissionClass=StrictOffload)";
                    await LogLifecycleEvent(instance, ServerLogLevel.Error,
                        $"{summary} Start refused ({reason}).");
                    throw new MemoryBudgetExceededException(
                        $"{summary} Start refused by {reason}.");
                }

                if (_settings.MemoryGuardMode != MemoryGuardMode.Off)
                    await LogLifecycleEvent(instance, ServerLogLevel.Warning,
                        $"{summary} Starting anyway (MemoryGuardMode=Warn).");
            }

            // Set status to Starting and persist immediately — then offload to background task
            instance.Status = ServerStatus.Starting;
            await _context.SaveChangesAsync(cancellationToken);
        }
        _limiter.Touch(instance.Id);
        await LogLifecycleEvent(instance, ServerLogLevel.Info,
            $"{(isRestart ? "Restarting" : "Starting")} server '{instance.Name}' on port {instance.Port}...");

        var progressEvent = new StartupProgressEvent
        {
            InstanceId = instance.Id,
            EventType = StartupEventType.Starting,
            Message = $"Server '{instance.Name}' is {(isRestart ? "restarting" : "starting")}...",
            ElapsedSeconds = 0
        };
        await BroadcastStartupProgress(progressEvent);

        // Offload the actual startup to a background task so the API returns immediately
        var scopeFactory = _scopeFactory;
        var limiter = _limiter;
        Func<ModelPreset, int?, Func<StartupProgressEvent, Task>?, CancellationToken, Task<bool>> invokeProvider =
            isRestart ? provider.RestartProcessAsync : provider.StartProcessAsync;

        // A cold start must outlive the triggering HTTP request: clients time out while a model is
        // loading, but the server should still become ready for the queue. The provider's own
        // startup timeout bounds this work.
        var coldStart = Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            var coldStartResult = "error";
            try
            {
                using var scope = scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();

                bool started = await invokeProvider(
                    preset!, instance.Port,
                    async (e) =>
                    {
                        e.InstanceId = instance.Id; // ensure correct ID
                        if (e.EventType == StartupEventType.Healthy)
                        {
                            var inst = await context.ServerInstances.FindAsync(instance.Id);
                            if (inst != null)
                            {
                                inst.Status = ServerStatus.Running;
                                inst.Url = $"http://{urlHost}:{instance.Port}";
                                inst.IsHealthy = true;
                                // A healthy start clears the crash/restart budget so a later crash
                                // gets the full number of attempts.
                                inst.RestartCount = 0;
                                // Idle-unload clock starts once the model is actually loaded.
                                limiter.Touch(instance.Id);
                                await LogLifecycleEvent(inst, ServerLogLevel.Info,
                                    $"Server '{inst.Name}' started successfully on {inst.Url}.");
                            }
                        }
                        else if (e.EventType == StartupEventType.Error)
                        {
                            var inst = await context.ServerInstances.FindAsync(instance.Id);
                            if (inst != null)
                            {
                                inst.Status = ServerStatus.Error;
                                inst.IsHealthy = false;
                                await LogLifecycleEvent(inst, ServerLogLevel.Error,
                                    $"Server '{inst.Name}' failed to start: {e.Message}");
                            }
                        }
                        await context.SaveChangesAsync();
                        await BroadcastStartupProgress(e);

                        // A provider-reported startup failure must wake up requests already
                        // waiting in the queue; otherwise they only fail at the queue timeout.
                        if (e.EventType == StartupEventType.Error)
                        {
                            await NotifyStartupFailureAsync(instance.Id, preset!.Id,
                                $"Server '{instance.Name}' failed to start: {e.Message}");
                        }
                    },
                    CancellationToken.None);

                if (!started)
                {
                    // Best-effort teardown: a failed start may still have a wrapper process
                    // connected (it launched fine, but the server it was told to run never
                    // came up healthy) — leaving it running would orphan it, since nothing else
                    // is watching an instance stuck in Error.
                    try { await provider.StopProcessAsync(CancellationToken.None); } catch { /* best effort */ }

                    var inst = await context.ServerInstances.FindAsync(instance.Id);
                    if (inst != null)
                    {
                        inst.Status = ServerStatus.Error;
                        inst.IsHealthy = false;
                        await LogLifecycleEvent(inst, ServerLogLevel.Error,
                            $"Server '{inst.Name}' failed to start.");
                    }
                    await context.SaveChangesAsync();

                    await BroadcastStartupProgress(new StartupProgressEvent
                    {
                        InstanceId = instance.Id,
                        EventType = StartupEventType.Error,
                        Message = $"Server '{instance.Name}' failed to start."
                    });

                    await NotifyStartupFailureAsync(instance.Id, preset!.Id,
                        $"Server '{instance.Name}' failed to start.");
                }
                else
                {
                    coldStartResult = "ok";
                }
            }
            catch (OperationCanceledException)
            {
                coldStartResult = "cancelled";
                // Same rationale as above — an exception during startup can still leave a
                // wrapper process connected and running; tear it down rather than orphan it.
                try { await provider.StopProcessAsync(CancellationToken.None); } catch { /* best effort */ }

                using var scope2 = scopeFactory.CreateScope();
                var context2 = scope2.ServiceProvider.GetRequiredService<LRDbContext>();
                var inst = await context2.ServerInstances.FindAsync(instance.Id);
                if (inst != null)
                {
                    inst.Status = ServerStatus.Error;
                    inst.IsHealthy = false;
                    await LogLifecycleEvent(inst, ServerLogLevel.Error,
                        $"Server '{inst.Name}' startup was cancelled.");
                }
                await context2.SaveChangesAsync();
                await NotifyStartupFailureAsync(instance.Id, preset!.Id,
                    $"Server '{instance.Name}' startup was cancelled.");
            }
            catch (Exception ex)
            {
                // Same rationale as above — an exception during startup can still leave a
                // wrapper process connected and running; tear it down rather than orphan it.
                try { await provider.StopProcessAsync(CancellationToken.None); } catch { /* best effort */ }

                using var scope2 = scopeFactory.CreateScope();
                var context2 = scope2.ServiceProvider.GetRequiredService<LRDbContext>();

                var inst = await context2.ServerInstances.FindAsync(instance.Id);
                if (inst != null)
                {
                    inst.Status = ServerStatus.Error;
                    inst.IsHealthy = false;
                    await LogLifecycleEvent(inst, ServerLogLevel.Error,
                        $"Server '{inst.Name}' crashed during startup: {ex.Message}");
                }
                await context2.SaveChangesAsync();

                await BroadcastStartupProgress(new StartupProgressEvent
                {
                    InstanceId = instance.Id,
                    EventType = StartupEventType.Error,
                    Message = ex.Message
                });

                await NotifyStartupFailureAsync(instance.Id, preset!.Id,
                    $"Server '{instance.Name}' crashed during startup: {ex.Message}");
            }
            finally
            {
                _metrics?.RecordColdStart(instance.Name, preset?.Name, coldStart.Elapsed.TotalSeconds, coldStartResult);
            }
        }, cancellationToken);

        // Return immediately — startup is in progress
        return true;
    }

    public async Task StopAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await GetInstanceOrThrow(instanceId);
        if (instance.Status != ServerStatus.Running && instance.Status != ServerStatus.Error)
            return;

        instance.Status = ServerStatus.Stopping;
        await LogLifecycleEvent(instance, ServerLogLevel.Info,
            $"Stopping server '{instance.Name}'...");

        var provider = GetOrCreateProvider(instance);
        try
        {
            await provider.StopProcessAsync(cancellationToken);
            instance.Status = ServerStatus.Idle;
            await LogLifecycleEvent(instance, ServerLogLevel.Info,
                $"Server '{instance.Name}' stopped successfully.");
        }
        catch (Exception ex)
        {
            instance.Status = ServerStatus.Error;
            await LogLifecycleEvent(instance, ServerLogLevel.Error,
                $"Error stopping server '{instance.Name}': {ex.Message}");
            throw;
        }

        await _context.SaveChangesAsync();
    }

    public async Task<bool> RestartWithPresetAsync(Guid instanceId, Guid presetId, CancellationToken cancellationToken = default)
    {
        var instance = await _context.ServerInstances
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == instanceId)
            ?? throw new KeyNotFoundException($"Server instance {instanceId} not found.");
        _ = await _context.ModelPresets.FindAsync(presetId) ?? throw new ArgumentException("Preset not found.", nameof(presetId));

        instance.ActivePresetId = presetId;
        await _context.SaveChangesAsync();

        if (instance.Status != ServerStatus.Running)
            return await StartAsync(instanceId, cancellationToken);

        // Live-swap the model without a full stop, so companion/support processes (e.g. a GPU
        // VRAM keeper) aren't disturbed by the preset change.
        return await StartOrRestartAsync(instance, isRestart: true, cancellationToken);
    }

    public async Task<bool> StartWithPresetAsync(Guid instanceId, Guid presetId, CancellationToken cancellationToken = default)
    {
        var instance = await GetInstanceOrThrow(instanceId);
        if (instance.Status != ServerStatus.Idle && instance.Status != ServerStatus.Error)
            throw new InvalidOperationException($"Cannot start server '{instance.Name}' — current status is {instance.Status}. Stop it first.");

        var preset = await _context.ModelPresets.FindAsync(presetId)
            ?? throw new ArgumentException("Preset not found.", nameof(presetId));

        instance.ActivePresetId = presetId;
        await _context.SaveChangesAsync();

        return await StartAsync(instanceId, cancellationToken);
    }

    public async Task<bool> TryAutoStartAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await GetInstanceOrThrow(instanceId);

        // Already running — nothing to do
        if (instance.Status == ServerStatus.Running)
            return true;

        // Don't interrupt in-flight operations
        if (instance.Status == ServerStatus.Starting || instance.Status == ServerStatus.Stopping)
            return false;

        // Must have a valid active preset to auto-start
        if (!instance.ActivePresetId.HasValue)
            return false;

        var preset = await _context.ModelPresets.FindAsync(instance.ActivePresetId.Value);
        if (preset is null || string.IsNullOrWhiteSpace(preset.ModelPath))
            return false;

        try
        {
            return await StartAsync(instanceId, cancellationToken);
        }
        catch (MemoryBudgetExceededException)
        {
            // The admission guard refused the start; surface the clear 503 instead of
            // swallowing it and leaving the request to hang in the queue.
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ServerInstance?> GetHealthAsync(Guid instanceId)
    {
        // Return the tracked entity directly so callers can modify runtime state (IsBusy) 
        // and have it persist within the same request scope.
        var instance = await _context.ServerInstances.FindAsync(instanceId);
        return instance;
    }

    public async Task<IReadOnlyList<ServerInstance>> GetAllInstancesAsync()
    {
        var instances = await _context.ServerInstances.AsNoTracking().ToListAsync();
        return instances.Select(ToSnapshot).ToList().AsReadOnly();
    }

    public IReadOnlyList<ServerInstance> GetAllInstances()
    {
        return _context.ServerInstances.AsNoTracking().ToList().Select(ToSnapshot).ToList().AsReadOnly();
    }

    /// <summary>
    /// Copy every persisted scalar into a detached snapshot. Callers (routing, idle unload, the
    /// dashboard) rely on the full row; do not add a property to ServerInstance without adding it
    /// here, or features silently read defaults (this was the idle-unload bug).
    /// </summary>
    private static ServerInstance ToSnapshot(ServerInstance source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Engine = source.Engine,
        Status = source.Status,
        IsHealthy = source.IsHealthy,
        ActivePresetId = source.ActivePresetId,
        Url = source.Url,
        Port = source.Port,
        LastErrorMessage = source.LastErrorMessage,
        LastErrorTime = source.LastErrorTime,
        RestartCount = source.RestartCount,
        MaxRestarts = source.MaxRestarts,
        MemoryGroup = source.MemoryGroup,
        IdleUnloadMinutes = source.IdleUnloadMinutes,
        IsEnabled = source.IsEnabled,
        DisabledReason = source.DisabledReason,
        DisabledAtUtc = source.DisabledAtUtc,
        PendingStop = source.PendingStop,
        DrainDeadlineUtc = source.DrainDeadlineUtc,
        Priority = source.Priority,
        AgentId = source.AgentId,
    };

    public async Task<BackendConfig> UpdateBackendConfigAsync(Guid instanceId, BackendConfigData configData)
    {
        var config = await _context.BackendConfigs.FirstOrDefaultAsync(c => c.ServerInstanceId == instanceId)
            ?? throw new KeyNotFoundException($"Backend config for server {instanceId} not found.");

        config.InstallFolderPath = configData.InstallFolderPath;
        config.CompanionAppPath = configData.CompanionAppPath;
        config.EnvironmentSetupCommand = configData.EnvironmentSetupCommand;
        config.EngineBuildId = configData.EngineBuildId;

        await _context.SaveChangesAsync();
        return config;
    }

    /// <summary>
    /// Turns a persisted <see cref="BackendConfig"/> into the DTO the provider is configured with,
    /// resolving <see cref="BackendConfig.EngineBuildId"/> to the managed build's install folder
    /// (falling back to the manually-entered folder path when no build is bound or it's not ready).
    /// </summary>
    private async Task<BackendConfigData> ResolveConfigDataAsync(BackendConfig config)
    {
        var folderPath = config.InstallFolderPath;

        if (config.EngineBuildId is { } buildId)
        {
            var build = await _context.EngineBuilds.FindAsync(buildId);
            if (build is { Status: Models.EngineBuildStatus.Ready } && !string.IsNullOrWhiteSpace(build.InstallPath))
                folderPath = build.InstallPath;
        }

        var data = new BackendConfigData
        {
            InstallFolderPath = folderPath,
            CompanionAppPath = config.CompanionAppPath,
            EnvironmentSetupCommand = config.EnvironmentSetupCommand,
            EngineBuildId = config.EngineBuildId,
        };

        var agentId = await _context.ServerInstances
            .Where(s => s.Id == config.ServerInstanceId)
            .Select(s => s.AgentId)
            .FirstOrDefaultAsync();
        if (agentId is { } id && await _context.RemoteAgents.FindAsync(id) is { } agent)
        {
            data.AgentId = agent.Id;
            data.RemoteHost = agent.EffectiveHost;
            data.RemoteIsWindows = agent.IsWindows;
        }

        return data;
    }

    public async Task RemoveInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await _context.ServerInstances.FindAsync(instanceId);
        if (instance is not null && (instance.Status == ServerStatus.Running || instance.Status == ServerStatus.Error))
            await StopAsync(instanceId, cancellationToken);

        if (instance is not null)
        {
            _context.ServerInstances.Remove(instance);
            await _context.SaveChangesAsync();

            // Drop the server's memory group if nothing else references it any more.
            if (instance.MemoryGroup is { } groupName
                && !await _context.ServerInstances.AnyAsync(s => s.MemoryGroup == groupName, cancellationToken)
                && await _context.MemoryGroups.FindAsync([groupName], cancellationToken) is { } group)
            {
                _context.MemoryGroups.Remove(group);
                await _context.SaveChangesAsync();
            }
        }

        _registry.Remove(instanceId);
    }

    public async Task<string?> GetStartCommandAsync(Guid instanceId)
    {
        var instance = await _context.ServerInstances
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == instanceId);

        if (instance is null) return null;

        // Re-configure provider with latest config
        var provider = GetOrCreateProvider(instance);
        if (instance.Config is not null)
        {
            provider.Configure(await ResolveConfigDataAsync(instance.Config));
        }

        // Get active preset
        ModelPreset? preset = null;
        if (instance.ActivePresetId.HasValue)
        {
            preset = await _context.ModelPresets.FindAsync(instance.ActivePresetId.Value);
        }

        if (preset is null || string.IsNullOrWhiteSpace(preset.ModelPath))
            return null;

        return provider.GetStartCommand(preset, instance.Port);
    }

    /// <summary>
    /// Broadcasts a startup progress event to all connected SignalR clients.
    /// </summary>
    private async Task BroadcastStartupProgress(StartupProgressEvent @event)
    {
        try
        {
            await _progressPublisher.PublishAsync(@event);
        }
        catch
        {
            // Ignore SignalR broadcast failures — don't let them break startup
        }
    }

    /// <summary>
    /// Best-effort: tell queued requests that this server's start failed so they answer 503
    /// instead of waiting for the queue timeout. Requests whose model still has a loaded replica
    /// are left queued for that replica. Never throws.
    /// </summary>
    private async Task NotifyStartupFailureAsync(Guid serverId, Guid? failedPresetId, string reason)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();

            IReadOnlyCollection<Guid> failedPresetIds = failedPresetId is { } presetId
                ? [presetId]
                // No preset was resolved for this start — fail requests targeting any preset this
                // server hosts (queued requests carry the model's replica preset ids).
                : await context.ModelPresets.AsNoTracking()
                    .Where(p => p.ServerInstanceId == serverId)
                    .Select(p => p.Id)
                    .ToListAsync();

            foreach (var id in failedPresetIds)
            {
                var alternatives = await StartupFailureNotification.FindUsableAlternativesAsync(context, id);
                StartupFailureNotification.FailPending(_requestQueue, [id], reason, alternatives);
            }
        }
        catch (Exception ex)
        {
            // A queue notification must never mask the startup error that triggered it.
            System.Diagnostics.Debug.WriteLine($"Failed to fail queued requests after a startup error: {ex.Message}");
        }
    }

    public IBackendProvider? GetProvider(Guid instanceId)
    {
        return _registry.TryGet(instanceId, out var provider) ? provider : null;
    }

    public async Task UpdateHealthAsync(Guid instanceId, bool isHealthy)
    {
        var instance = await _context.ServerInstances.FindAsync(instanceId);
        if (instance is not null)
        {
            instance.IsHealthy = isHealthy;
            await _context.SaveChangesAsync();
        }
    }

    public async Task<bool> TryReattachAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await _context.ServerInstances
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == instanceId, cancellationToken);
        if (instance is null) return false;

        var provider = GetOrCreateProvider(instance);
        if (instance.Config is not null)
            provider.Configure(await ResolveConfigDataAsync(instance.Config));

        var previous = instance.Status;
        bool reattached;
        try
        {
            reattached = await provider.TryReconnectAsync(cancellationToken);
        }
        catch
        {
            reattached = false;
        }

        if (reattached)
        {
            instance.Status = ServerStatus.Running;
            instance.IsHealthy = await provider.HealthCheckAsync(cancellationToken);
            if (instance.Config is not null && (await ResolveConfigDataAsync(instance.Config)).RemoteHost is { Length: > 0 } host)
                instance.Url = $"http://{host}:{instance.Port}";
            await _context.SaveChangesAsync(cancellationToken);
            if (previous != ServerStatus.Running)
                await LogLifecycleEvent(instance, ServerLogLevel.Info, $"Re-attached to server '{instance.Name}', which kept running.");
            return true;
        }

        if (previous is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Reconnecting)
        {
            instance.Status = ServerStatus.Error;
            instance.IsHealthy = false;
            instance.LastErrorMessage = "The server was no longer running when its host reconnected.";
            instance.LastErrorTime = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            await LogLifecycleEvent(instance, ServerLogLevel.Warning, instance.LastErrorMessage);
        }
        return false;
    }

    private async Task<ServerInstance> GetInstanceOrThrow(Guid instanceId)
    {
        var instance = await _context.ServerInstances.FindAsync(instanceId)
            ?? throw new KeyNotFoundException($"Server instance {instanceId} not found.");
        return instance;
    }

    private IBackendProvider GetOrCreateProvider(ServerInstance instance)
    {
        // Check registry first (fast path — already registered from CreateInstanceAsync or previous call)
        if (_registry.TryGet(instance.Id, out var provider))
            return provider!;

        // Lazy registration: create and register a provider for the instance's engine.
        // This handles cases where the app was restarted and existing DB instances
        // don't have in-memory providers yet.
        provider = _providerFactory.Create(instance.Engine);
        if (provider is null)
            throw new InvalidOperationException($"No backend provider available for engine {instance.Engine} on instance {instance.Id}.");

        // Set server instance reference so provider can log to DB and detect crashes
        provider.SetServerInstance(instance);

        _registry.Register(instance.Id, provider);
        return provider;
    }

    /// <summary>
    /// Simple port increment strategy. In production, this should check actual port availability.
    /// </summary>
    private async Task<int> GetNextAvailablePort()
    {
        var basePort = 8080;
        var usedPorts = await _context.ServerInstances.Select(i => i.Port).ToListAsync();
        for (int p = basePort; ; p++)
        {
            if (!usedPorts.Contains(p))
                return p;
        }
    }

    private static long ToMb(long bytes) => bytes / (1024 * 1024);

    /// <summary>
    /// Logs a lifecycle event to the database via scoped resolution of IServerLogService.
    /// This ensures start/stop/crash events are always persisted regardless of provider state.
    /// </summary>
    private async Task LogLifecycleEvent(ServerInstance instance, ServerLogLevel level, string message)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var logService = scope.ServiceProvider.GetRequiredService<IServerLogService>();
            await logService.LogAsync(instance, level, message);
        }
        catch (Exception ex)
        {
            // Don't let logging failures break server lifecycle operations
            System.Diagnostics.Debug.WriteLine($"Failed to persist lifecycle event: {ex.Message}");
        }
    }
}
