using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using LR.Application.Services;
using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Wrapper;

namespace LR.Application.Agents;

/// <summary>
/// Owns every live agent connection: reads what agents send, relays wrapper traffic between
/// agents and the providers' process managers (as <see cref="IRemoteWrapperConnector"/>), answers
/// path checks, pushes updates, and hands job progress/results to <see cref="AgentDeploymentService"/>.
/// </summary>
public sealed class AgentConnectionManager : IRemoteWrapperConnector
{
    private const int MaxActivityEntries = 200;
    private static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, AgentConnection> _connections = new();
    private readonly ConcurrentDictionary<Guid, string> _departing = new();
    private readonly ConcurrentDictionary<Guid, byte> _standby = new();
    private readonly ConcurrentDictionary<Guid, RemoteWrapperTransport> _transports = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<RemoteWrapperTransport?>> _pendingAttaches = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<List<AgentPathStatus>>> _pendingPathChecks = new();
    private readonly ConcurrentDictionary<Guid, LinkedList<AgentActivity>> _activity = new();

    /// <summary>Last automatic update pushed per agent, so one that comes back unchanged isn't pushed again in a loop.</summary>
    private readonly ConcurrentDictionary<Guid, (string Version, DateTime At)> _autoUpdates = new();
    private static readonly TimeSpan AutoUpdateRetryAfter = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IServiceProvider _services;
    private readonly AgentPackageCatalog _packages;
    private readonly GatewaySettings _gatewaySettings;
    private readonly NodeTelemetryRecorder _telemetry;
    private readonly ILogger<AgentConnectionManager> _logger;

    public AgentConnectionManager(
        IServiceScopeFactory scopeFactory,
        IServiceProvider services,
        AgentPackageCatalog packages,
        GatewaySettings gatewaySettings,
        NodeTelemetryRecorder telemetry,
        ILogger<AgentConnectionManager> logger)
    {
        _scopeFactory = scopeFactory;
        _services = services;
        _packages = packages;
        _gatewaySettings = gatewaySettings;
        _telemetry = telemetry;
        _logger = logger;
    }

    private AgentDeploymentService Deployment => _services.GetRequiredService<AgentDeploymentService>();

    // ==================== QUERIES ====================

    public bool IsAgentOnline(Guid agentId) =>
        _connections.TryGetValue(agentId, out var c) && c.IsOpen
        && !_departing.ContainsKey(agentId) && !_standby.ContainsKey(agentId);

    public AgentConnection? GetConnection(Guid agentId) =>
        _connections.TryGetValue(agentId, out var c) && c.IsOpen ? c : null;

    /// <summary>True while the node is deliberately detaching/moving to another router.</summary>
    public bool IsAgentDeparting(Guid agentId) => _departing.ContainsKey(agentId);

    public IReadOnlyList<AgentActivity> GetActivity(Guid agentId)
    {
        if (!_activity.TryGetValue(agentId, out var list)) return [];
        lock (list) return list.Reverse().ToList();
    }

    public void Log(Guid agentId, string level, string message)
    {
        var list = _activity.GetOrAdd(agentId, _ => new LinkedList<AgentActivity>());
        lock (list)
        {
            list.AddLast(new AgentActivity(DateTime.UtcNow, level, message));
            while (list.Count > MaxActivityEntries) list.RemoveFirst();
        }
    }

    // ==================== SENDING ====================

    /// <summary>Sends to a connected agent; throws <see cref="InvalidOperationException"/> when it's offline.</summary>
    public async Task SendAsync(Guid agentId, AgentMessage message, CancellationToken ct = default)
    {
        var connection = GetConnection(agentId) ?? throw new InvalidOperationException("The agent is offline.");
        try
        {
            await connection.SendAsync(message, ct);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Asks the agent which of <paramref name="paths"/> exist. Null when it's offline or doesn't answer.</summary>
    public async Task<List<AgentPathStatus>?> CheckPathsAsync(Guid agentId, IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return [];
        var requestId = Guid.NewGuid();
        var tcs = new TaskCompletionSource<List<AgentPathStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPathChecks[requestId] = tcs;
        try
        {
            await SendAsync(agentId, new CheckPathsMessage { RequestId = requestId, Paths = paths.ToList() }, ct);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return null;
        }
        finally
        {
            _pendingPathChecks.TryRemove(requestId, out _);
        }
    }

    /// <summary>Pushes the router's packaged agent version to the agent if it runs something else.</summary>
    public async Task<string?> RequestUpdateAsync(Guid agentId, bool force, CancellationToken ct = default)
    {
        var connection = GetConnection(agentId) ?? throw new InvalidOperationException("The agent is offline.");
        var rid = connection.Hello?.Rid;
        var package = _packages.Find(rid);
        var version = _packages.LatestVersion;
        if (package is null || version is null)
            throw new InvalidOperationException($"This router has no agent package for {rid ?? "this platform"} — see the Agents page.");
        if (!force && string.Equals(connection.Hello?.Version, version, StringComparison.OrdinalIgnoreCase))
            return null;

        connection.UpdateRequestedFor = version;
        await connection.SendAsync(new UpdateAgentMessage
        {
            Version = version,
            Sha256 = package.Value.Entry.Sha256,
            Size = package.Value.Entry.Size,
        }, ct);
        Log(agentId, "info", $"Asked the agent to update from {connection.Hello?.Version} to {version}.");
        return version;
    }

    // ==================== WRAPPER RELAY (IRemoteWrapperConnector) ====================

    public async Task<IWrapperTransport?> AttachAsync(Guid agentId, Guid instanceId, bool launch, CancellationToken ct)
    {
        var connection = GetConnection(agentId);
        if (connection is null) return null;

        var tcs = new TaskCompletionSource<RemoteWrapperTransport?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_pendingAttaches.TryRemove(instanceId, out var stale))
            stale.TrySetResult(null);
        _pendingAttaches[instanceId] = tcs;

        try
        {
            await connection.SendAsync(new AttachWrapperMessage { InstanceId = instanceId, Launch = launch }, ct);
            return await tcs.Task.WaitAsync(AttachTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The agent didn't answer the request to attach to this server's wrapper.");
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            _pendingAttaches.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<RemoteWrapperTransport?>>(instanceId, tcs));
        }
    }

    private void OnTransportDisposed(RemoteWrapperTransport transport) =>
        _transports.TryRemove(new KeyValuePair<Guid, RemoteWrapperTransport>(transport.InstanceId, transport));

    // ==================== CONNECTION LIFECYCLE ====================

    /// <summary>Serves one accepted agent WebSocket until it closes.</summary>
    public async Task RunAsync(Guid agentId, WebSocket socket, string remoteAddress, CancellationToken ct)
    {
        var connection = new AgentConnection(agentId, socket, remoteAddress);
        if (_connections.TryGetValue(agentId, out var previous))
        {
            Log(agentId, "warning", "A new connection replaced the previous one.");
            await previous.CloseAsync("replaced by a newer connection");
        }
        _connections[agentId] = connection;
        Log(agentId, "info", $"Connected from {remoteAddress}.");

        try
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                connection.LastMessageAt = DateTime.UtcNow;
                AgentMessage? parsed;
                try
                {
                    parsed = AgentProtocol.Deserialize(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Unparseable message from agent {AgentId}.", agentId);
                    continue;
                }
                if (parsed is null) continue;

                try
                {
                    await HandleAsync(connection, parsed, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Handling {Type} from agent {AgentId} failed.", parsed.GetType().Name, agentId);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // Connection dropped.
        }
        finally
        {
            if (_connections.TryGetValue(agentId, out var current) && ReferenceEquals(current, connection))
            {
                _connections.TryRemove(agentId, out _);
                Log(agentId, "warning", "Disconnected.");
                await MarkDisconnectedAsync(agentId);
            }

            // Every relayed wrapper of this agent loses its path; their process managers see the
            // transport close and re-attach when the agent is back. Backends keep running meanwhile.
            foreach (var transport in _transports.Values.Where(t => ReferenceEquals(t.Connection, connection)).ToList())
            {
                transport.Close();
                _transports.TryRemove(new KeyValuePair<Guid, RemoteWrapperTransport>(transport.InstanceId, transport));
            }
        }
    }

    private async Task HandleAsync(AgentConnection connection, AgentMessage message, CancellationToken ct)
    {
        if (_logger.IsEnabled(LogLevel.Debug) && message is not (WrapperFrameMessage { Frame: OutputLineEvent } or JobProgressMessage))
            _logger.LogDebug("Agent {AgentId} -> router: {Type}{Frame}", connection.AgentId, message.GetType().Name,
                message is WrapperFrameMessage f ? $" ({f.Frame.GetType().Name}, transport: {_transports.ContainsKey(f.InstanceId)})" : "");
        switch (message)
        {
            case AgentHelloMessage hello:
                await OnHelloAsync(connection, hello, ct);
                break;

            case AgentStatusMessage status:
                connection.SystemInfo = status.SystemInfo;
                await PersistStatusAsync(connection.AgentId, status.SystemInfo, ct);
                break;

            case WrapperAttachedMessage attached:
            {
                var transport = new RemoteWrapperTransport(connection, attached.InstanceId, attached.Hello, OnTransportDisposed);
                if (_transports.TryGetValue(attached.InstanceId, out var old))
                    old.Close();
                _transports[attached.InstanceId] = transport;
                if (!_pendingAttaches.TryGetValue(attached.InstanceId, out var tcs) || !tcs.TrySetResult(transport))
                {
                    // Nobody is waiting any more (timed out) — don't leave it registered.
                    await transport.DisposeAsync();
                }
                break;
            }

            case WrapperAttachFailedMessage failed:
                if (_pendingAttaches.TryGetValue(failed.InstanceId, out var failedTcs))
                {
                    if (failed.NotRunning) failedTcs.TrySetResult(null);
                    else failedTcs.TrySetException(new InvalidOperationException($"Agent: {failed.Error}"));
                }
                if (!failed.NotRunning)
                    Log(connection.AgentId, "error", $"Wrapper attach failed: {failed.Error}");
                break;

            case WrapperFrameMessage frame:
                if (_transports.TryGetValue(frame.InstanceId, out var target) && ReferenceEquals(target.Connection, connection))
                    target.Deliver(frame.Frame);
                break;

            case WrapperClosedMessage closed:
                if (_transports.TryRemove(closed.InstanceId, out var gone))
                    gone.Close();
                break;

            case JobProgressMessage progress:
                await Deployment.OnJobProgressAsync(connection.AgentId, progress);
                break;

            case JobCompletedMessage completed:
                await Deployment.OnJobCompletedAsync(connection.AgentId, completed);
                break;

            case AgentPathsReport report:
                if (_pendingPathChecks.TryGetValue(report.RequestId, out var pathsTcs))
                    pathsTcs.TrySetResult(report.Paths);
                break;

            case AgentLogMessage log:
                Log(connection.AgentId, log.Level, log.Message);
                break;

            case AgentHandoffStatusMessage handoff:
                await OnHandoffStatusAsync(connection.AgentId, handoff, ct);
                break;

            case AgentDetachingMessage detaching:
                await BeginDetachingAsync(connection.AgentId, detaching.TargetRouterName, detaching.TargetRouterUrl, ct);
                break;

            case AgentDetachedMessage detached:
                await CompleteDetachedAsync(connection.AgentId, detached.TargetRouterName, detached.TargetRouterUrl, detached.Summary, ct);
                break;

            case AgentDetachAbortedMessage aborted:
                await AbortDetachingAsync(connection.AgentId, aborted.Reason, ct);
                break;
        }
    }

    private async Task OnHandoffStatusAsync(Guid agentId, AgentHandoffStatusMessage status, CancellationToken ct)
    {
        var phase = (status.Phase ?? string.Empty).ToLowerInvariant();
        var level = phase is "failed" or "rejected" or "expired" ? "error" : "info";
        if (!string.IsNullOrWhiteSpace(status.Message))
            Log(agentId, level, status.Message);
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        if (await context.RemoteAgents.FindAsync([agentId], ct) is { } agent)
        {
            if (phase is "failed" or "rejected" or "expired")
            {
                agent.HandoffNote = null;
                agent.HandoffTargetName = null;
                agent.HandoffTargetUrl = null;
            }
            else
            {
                agent.HandoffNote = status.Message ?? (status.TargetName is { Length: > 0 } ? $"Waiting for approval on {status.TargetName}…" : null);
                if (phase is "requested" or "busy" or "approved" or "cleaning" or "requesting")
                {
                    agent.HandoffTargetName = status.TargetName ?? agent.HandoffTargetName;
                    agent.HandoffTargetUrl = status.TargetUrl ?? agent.HandoffTargetUrl;
                }
            }
            await context.SaveChangesAsync(ct);
        }
    }

    private async Task BeginDetachingAsync(Guid agentId, string targetName, string targetUrl, CancellationToken ct)
    {
        _departing[agentId] = targetName;
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        if (await context.RemoteAgents.FindAsync([agentId], ct) is { } agent)
        {
            agent.HandoffTargetName = targetName;
            agent.HandoffTargetUrl = targetUrl;
            agent.HandoffStartedAt = DateTime.UtcNow;
            agent.HandoffCompletedAt = null;
            agent.HandoffSummary = null;
            agent.HandoffNote = $"Moving to {targetName}…";
            await context.SaveChangesAsync(ct);
        }
        Log(agentId, "warning", $"Node is moving to {targetName} ({targetUrl}); routing and new work are paused.");

        // Fail queued work for this node's presets immediately. Requests with a loaded replica
        // of the same model stay queued; the rest answer 503 with a clear reason.
        try
        {
            using var qscope = _scopeFactory.CreateScope();
            var qcontext = qscope.ServiceProvider.GetRequiredService<LRDbContext>();
            var queue = _services.GetRequiredService<IRequestQueueService>();
            var presets = await qcontext.ModelPresets.AsNoTracking()
                .Where(p => p.ServerInstance != null && p.ServerInstance.AgentId == agentId)
                .Select(p => p.Id).ToListAsync(ct);
            var reason = $"Node is moving to {targetName}.";
            foreach (var presetId in presets)
            {
                var alternatives = await StartupFailureNotification.FindUsableAlternativesAsync(qcontext, presetId, ct);
                queue.FailPendingForPresets([presetId], reason, alternatives);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not clear queued requests while node {AgentId} moves.", agentId);
        }
    }

    private async Task CompleteDetachedAsync(Guid agentId, string targetName, string targetUrl, AgentCleanupSummary summary, CancellationToken ct)
    {
        _departing.TryRemove(agentId, out _);
        _standby[agentId] = 0;
        var now = DateTime.UtcNow;
        var summaryText = summary.ToDisplayString();
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var agent = await context.RemoteAgents.FindAsync([agentId], ct);
        if (agent is null) return;

        agent.HandoffTargetName = targetName;
        agent.HandoffTargetUrl = targetUrl;
        agent.HandoffStartedAt ??= now;
        agent.HandoffCompletedAt = now;
        agent.HandoffSummary = summaryText;
        agent.HandoffNote = null;
        // Standby nodes must be re-claimed (handoff code/enrollment) before they can reconnect.
        agent.SecretHash = string.Empty;

        var servers = await context.ServerInstances.Where(s => s.AgentId == agentId).ToListAsync(ct);
        foreach (var server in servers)
        {
            server.Status = ServerStatus.Idle;
            server.IsHealthy = false;
            server.LastErrorMessage = null;
            server.LastErrorTime = null;
            server.Url = null;
            server.RestartCount = 0;
        }

        var reason = $"Cancelled — node moved to {targetName}.";
        foreach (var build in await context.EngineBuilds
                     .Where(b => b.AgentId == agentId && (b.Status == EngineBuildStatus.Pending || b.Status == EngineBuildStatus.Downloading || b.Status == EngineBuildStatus.Building))
                     .ToListAsync(ct))
        {
            build.Status = EngineBuildStatus.Cancelled;
            build.StatusMessage = reason;
        }
        foreach (var model in await context.LocalModels
                     .Where(m => m.AgentId == agentId && m.Status == ModelStatus.Downloading)
                     .ToListAsync(ct))
        {
            model.Status = ModelStatus.Cancelled;
            model.StatusMessage = reason;
            model.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);

        foreach (var server in servers)
        {
            try { _services.GetRequiredService<IServerConcurrencyLimiter>().Clear(server.Id); } catch { }
            try { _services.GetRequiredService<ILiveSpeedTracker>().Reset(server.Id); } catch { }
        }
        Log(agentId, "warning", $"Moved to {targetName} ({targetUrl}): {summaryText}.");
    }

    private async Task AbortDetachingAsync(Guid agentId, string reason, CancellationToken ct)
    {
        _departing.TryRemove(agentId, out _);
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        if (await context.RemoteAgents.FindAsync([agentId], ct) is { } agent)
        {
            agent.HandoffTargetName = null;
            agent.HandoffTargetUrl = null;
            agent.HandoffStartedAt = null;
            agent.HandoffCompletedAt = null;
            agent.HandoffSummary = null;
            agent.HandoffNote = null;
        }
        var servers = await context.ServerInstances.Where(s => s.AgentId == agentId).ToListAsync(ct);
        foreach (var server in servers)
        {
            server.Status = ServerStatus.Idle;
            server.IsHealthy = false;
            server.LastErrorMessage = null;
            server.LastErrorTime = null;
            server.Url = null;
        }
        await context.SaveChangesAsync(ct);
        Log(agentId, "error", $"Move aborted: {reason}");
    }

    private async Task OnHelloAsync(AgentConnection connection, AgentHelloMessage hello, CancellationToken ct)
    {
        connection.Hello = hello;
        connection.SystemInfo = hello.SystemInfo;

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var agent = await context.RemoteAgents.FindAsync([connection.AgentId], ct);
        if (agent is null)
        {
            await connection.CloseAsync("unknown agent");
            return;
        }

        agent.Version = hello.Version;
        agent.Rid = hello.Rid;
        agent.Os = hello.Os;
        agent.Arch = hello.Arch;
        agent.Hostname = hello.Hostname;
        agent.OsDescription = hello.OsDescription;
        agent.DataDirectory = hello.DataDirectory;
        agent.LastRemoteAddress = connection.RemoteAddress;
        agent.SystemInfoJson = JsonSerializer.Serialize(hello.SystemInfo, AgentProtocol.JsonOptions);
        agent.LastSeenAt = DateTime.UtcNow;
        agent.LastConnectedAt = DateTime.UtcNow;
        agent.LastError = null;
        agent.HandoffTargetName = null;
        agent.HandoffTargetUrl = null;
        agent.HandoffStartedAt = null;
        agent.HandoffCompletedAt = null;
        agent.HandoffSummary = null;
        agent.HandoffNote = null;
        if (hello.DirectPort is > 0)
            agent.DirectPort = hello.DirectPort;
        else if (hello.DirectPort == 0)
            agent.DirectPort = null;
        if (!string.IsNullOrWhiteSpace(hello.DirectToken))
            agent.DirectToken = hello.DirectToken;
        _departing.TryRemove(connection.AgentId, out _);
        _standby.TryRemove(connection.AgentId, out _);
        await context.SaveChangesAsync(ct);

        var library = await scope.ServiceProvider.GetRequiredService<IModelLibrarySettingsService>().GetAsync(ct);
        var builds = await scope.ServiceProvider.GetRequiredService<IEngineBuildSettingsService>().GetAsync(ct);
        var agentSettings = await scope.ServiceProvider.GetRequiredService<AgentSettingsService>().GetAsync(ct);
        await connection.SendAsync(new AgentWelcomeMessage
        {
            AgentId = agent.Id,
            Name = agent.Name,
            RouterName = AgentSettingsService.ResolveRouterName(agentSettings),
            LatestVersion = _packages.LatestVersion,
            HuggingFaceToken = library.HuggingFaceApiToken,
            GitHubToken = builds.GitHubApiToken,
            StatusIntervalSeconds = _gatewaySettings.NodeTelemetryIntervalSeconds,
        }, ct);
        Log(agent.Id, "info", $"Agent {hello.Version} on {hello.OsDescription ?? hello.Os} ({hello.Rid}), {hello.Wrappers.Count} wrapper(s) running.");

        if (agent.AutoUpdate && _packages.LatestVersion is { } latest
            && !string.Equals(hello.Version, latest, StringComparison.OrdinalIgnoreCase)
            && _packages.Find(hello.Rid) is not null)
        {
            if (_autoUpdates.TryGetValue(agent.Id, out var last) && last.Version == latest && DateTime.UtcNow - last.At < AutoUpdateRetryAfter)
            {
                Log(agent.Id, "warning", $"Still on {hello.Version} after being sent {latest}; not retrying for a while (see the agent's log).");
            }
            else
            {
                _autoUpdates[agent.Id] = (latest, DateTime.UtcNow);
                try { await RequestUpdateAsync(agent.Id, force: false, ct); }
                catch (Exception ex) { Log(agent.Id, "error", $"Couldn't push the update: {ex.Message}"); }
            }
        }
        else if (string.Equals(hello.Version, _packages.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            _autoUpdates.TryRemove(agent.Id, out _);
        }

        // Re-attach servers, reconcile files and interrupted jobs in the background so the read
        // loop is free to receive the attach replies this triggers.
        _ = Task.Run(() => Deployment.OnAgentConnectedAsync(agent.Id, hello, CancellationToken.None));

        await _telemetry.RecordAsync(agent.Id, hello.SystemInfo, agent.Name, ct);
    }

    private async Task PersistStatusAsync(Guid agentId, AgentSystemInfo info, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        string? agentName = null;
        if (await context.RemoteAgents.FindAsync([agentId], ct) is { } agent)
        {
            agent.SystemInfoJson = JsonSerializer.Serialize(info, AgentProtocol.JsonOptions);
            agent.LastSeenAt = DateTime.UtcNow;
            await context.SaveChangesAsync(ct);
            agentName = agent.Name;
        }
        await _telemetry.RecordAsync(agentId, info, agentName, ct);
    }

    private async Task MarkDisconnectedAsync(Guid agentId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
            if (await context.RemoteAgents.FindAsync(agentId) is { } agent)
            {
                agent.LastSeenAt = DateTime.UtcNow;
                await context.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't record the disconnect of agent {AgentId}.", agentId);
        }
    }

    /// <summary>Sends a move request to a connected agent; progress comes back as handoff messages.</summary>
    public async Task RequestHandoffAsync(Guid agentId, string handoffCode, string? currentRouterName = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(handoffCode))
            throw new InvalidOperationException("Paste a handoff code generated by the receiving router.");
        var connection = GetConnection(agentId) ?? throw new InvalidOperationException("The agent is offline.");
        if (connection.Hello?.SupportsHandoff != true)
            throw new InvalidOperationException("This node runs an older agent that can't switch routers live. Update the agent on the Nodes page first.");
        if (_departing.ContainsKey(agentId))
            throw new InvalidOperationException("This node is already moving to another router.");
        await connection.SendAsync(new AgentHandoffRequestMessage
        {
            HandoffCode = handoffCode.Trim(),
            CurrentRouterName = currentRouterName,
        }, ct);
        Log(agentId, "info", "Move requested — contacting the receiving router.");
    }

    /// <summary>Pushes the router's current display name to all connected agents.</summary>
    public async Task NotifyRouterNameAsync(string name, CancellationToken ct = default)
    {
        foreach (var connection in _connections.Values)
        {
            if (connection.IsOpen)
                await connection.SendAsync(new AgentRouterNameMessage { Name = name }, ct);
        }
    }

    /// <summary>Applies an HTTP detach notice from an agent that switched while its old connection was down.</summary>
    public async Task ApplyDetachNoticeAsync(Guid agentId, AgentDetachNoticeRequest notice, CancellationToken ct = default)
    {
        await BeginDetachingAsync(agentId, notice.TargetRouterName, notice.TargetRouterUrl, ct);
        await CompleteDetachedAsync(agentId, notice.TargetRouterName, notice.TargetRouterUrl, notice.Summary, ct);
    }

    /// <summary>Drops an agent's live connection (used when it's disabled or deleted).</summary>
    public async Task DisconnectAsync(Guid agentId, string reason)
    {
        if (_connections.TryGetValue(agentId, out var connection))
            await connection.CloseAsync(reason);
    }
}
