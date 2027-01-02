using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Rule-based routing engine that evaluates incoming requests and selects the best server instance.
/// Rules are evaluated by priority (lowest number first). If no rule matches, falls back to round-robin.
/// Uses EF Core for rule persistence; runtime state (_roundRobinIndex) is kept in-memory.
/// </summary>
public class RoutingEngine : IRoutingEngine
{
    private readonly LRDbContext _context;
    private readonly IServerManager _serverManager;
    private readonly IServerConcurrencyLimiter _concurrencyLimiter;
    private readonly GatewaySettings _settings;
    private readonly IApiKeyRequestContext _apiKeyContext;
    private readonly IEngineCatalog? _engines;
    private readonly IRemoteWrapperConnector? _remoteConnector;
    private int _roundRobinIndex;

    public RoutingEngine(
        LRDbContext context,
        IServerManager serverManager,
        IServerConcurrencyLimiter concurrencyLimiter,
        GatewaySettings settings,
        IApiKeyRequestContext apiKeyContext,
        IEngineCatalog? engines = null,
        IRemoteWrapperConnector? remoteConnector = null)
    {
        _context = context;
        _serverManager = serverManager;
        _concurrencyLimiter = concurrencyLimiter;
        _settings = settings;
        _apiKeyContext = apiKeyContext;
        _engines = engines;
        _remoteConnector = remoteConnector;
    }

    public async Task<RouteDecision?> RouteAsync(RouteRequest request, CancellationToken cancellationToken = default)
    {
        // Resolve every preset that answers to the requested model name. Presets on different
        // servers (nodes) with the same name form a replica pool, ordered by the server's
        // Priority (lower wins), then current load, then round-robin.
        var allPresets = await ResolveTargetPresetsAsync(request, cancellationToken);

        // A client asked for a model that isn't registered anywhere. Answer 404 instead of
        // silently handing the request to an unrelated server (and possibly starting it).
        if (allPresets.Count == 0 && !string.IsNullOrWhiteSpace(request.ModelName))
            throw new ModelNotFoundException(request.ModelName!);

        // A known model whose every replica has its model path marked unavailable stays
        // unavailable (503 with the reason) until the user rescans the library.
        var targetPresets = allPresets.Where(p => p.IsModelAvailable).ToList();
        if (allPresets.Count > 0 && targetPresets.Count == 0)
        {
            var first = allPresets[0];
            var reason = allPresets.Select(p => p.ModelUnavailableReason)
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                ?? "model path is unavailable; scan the model library after restoring it";
            throw new ModelUnavailableException(request.ModelName ?? first.Name,
                $"Model '{request.ModelName ?? first.Name}' is unavailable: {reason}");
        }
        if (targetPresets.Count != allPresets.Count)
        {
            request.CandidatePresetIds.Clear();
            request.CandidatePresetIds.UnionWith(targetPresets.Select(p => p.Id));
        }

        // Replicas hosted on an offline/standby/moving node can't serve or cold-start. If every
        // replica is on unavailable nodes, fail fast with the node state instead of queuing.
        targetPresets = await FilterAvailableNodesAsync(targetPresets, request.ModelName, cancellationToken);
        if (targetPresets.Count != allPresets.Count)
        {
            request.CandidatePresetIds.Clear();
            request.CandidatePresetIds.UnionWith(targetPresets.Select(p => p.Id));
        }

        var targetPreset = targetPresets.FirstOrDefault();

        // A chat request naming an image model (or the reverse) can't be served by any server —
        // say so instead of starting the model just to have it reject the request.
        if (targetPreset is not null
            && await GetInstanceAsync(targetPreset.ServerInstanceId, cancellationToken) is { } owner
            && ModalityOf(owner) != request.Modality)
            throw new ModelModalityMismatchException(targetPreset.Name, ModalityOf(owner), request.Modality);

        // 1. Evaluate rules by priority from database (admin-defined overrides)
        var rules = await _context.RoutingRules.OrderBy(r => r.Priority).ToListAsync(cancellationToken);

        foreach (var rule in rules)
        {
            if (!Matches(rule, request))
                continue;

            var instance = await GetInstanceAsync(rule.TargetServerInstanceId, cancellationToken);
            if (instance is null || ModalityOf(instance) != request.Modality)
                continue;
            if (instance.AgentId is { } ruleAgentId && _remoteConnector is not null && !_remoteConnector.IsAgentOnline(ruleAgentId))
                continue;

            // A rule can target a specific replica of the model; otherwise use the preferred one.
            var rulePreset = targetPresets.FirstOrDefault(p => p.ServerInstanceId == instance.Id) ?? targetPreset;
            var ready = await EnsureInstanceServesPresetAsync(instance, rulePreset, cancellationToken);
            if (ready is not null)
            {
                var decision = TryReserve(ready, rulePreset);
                if (decision is not null)
                    return decision;
            }
        }

        // 2. Known model — walk its replica pool in priority order.
        if (targetPresets.Count > 0)
        {
            var candidates = await BuildCandidatesAsync(targetPresets, cancellationToken);
            MemoryBudgetExceededException? memoryRejected = null;

            // Walk replicas in priority order and take the first one that can serve now:
            //  - warm with a free slot -> use it;
            //  - warm but full -> skip to the next replica (overflow);
            //  - idle/errored/other-model-and-idle -> start it and wait (this is what makes a
            //    higher-priority node cold-start instead of silently using a warm lower one);
            //  - busy with another model -> leave it alone and try the next replica;
            //  - strict memory admission refuses an over-budget start -> try the next replica.
            foreach (var candidate in candidates)
            {
                var instance = candidate.Instance;
                var preset = candidate.Preset;

                if (instance.Status == ServerStatus.Running
                    && instance.IsHealthy
                    && instance.ActivePresetId == preset.Id)
                {
                    var decision = TryReserve(instance, preset);
                    if (decision is not null)
                    {
                        request.PresetId = preset.Id;
                        _roundRobinIndex++;
                        return decision;
                    }
                    continue; // warm but at capacity — overflow to the next replica
                }

                if (instance.Status == ServerStatus.Starting || instance.Status == ServerStatus.Stopping)
                {
                    request.PresetId = preset.Id;
                    return null; // already coming up — queue until this replica is ready
                }

                if (instance.Status == ServerStatus.Running
                    && instance.IsHealthy
                    && instance.ActivePresetId != preset.Id
                    && _concurrencyLimiter.InFlight(instance.Id) > 0)
                    continue; // busy with another model — don't disrupt in-flight work

                if (instance.Status == ServerStatus.Error && instance.RestartCount >= instance.MaxRestarts)
                    continue;

                // Batch presets are never cold-started by normal traffic. The user starts them
                // explicitly from the dashboard; once running (handled above), they serve.
                if (preset.AdmissionClass == ModelAdmissionClass.Batch
                    && (instance.Status != ServerStatus.Running || instance.ActivePresetId != preset.Id))
                    continue;

                ServerInstance? ready;
                try
                {
                    ready = await EnsureInstanceServesPresetAsync(instance, preset, cancellationToken);
                }
                catch (MemoryBudgetExceededException ex)
                {
                    // Strict memory admission (or Enforce mode) refused this replica's start;
                    // another replica of the same model may still fit (e.g. CPU embedder).
                    memoryRejected = ex;
                    continue;
                }
                request.PresetId = preset.Id;

                if (ready is not null)
                {
                    var decision = TryReserve(ready, preset);
                    if (decision is not null)
                        return decision;
                    continue; // at capacity — try the next replica
                }

                // A start/restart was kicked off in the background (or it failed). Wait for it
                // when it is actually starting; otherwise move on to the next replica.
                var after = await GetInstanceAsync(instance.Id, cancellationToken);
                if (after?.Status == ServerStatus.Starting)
                    return null;
                if (after is { Status: ServerStatus.Running, IsHealthy: true } && after.ActivePresetId == preset.Id)
                {
                    var decision = TryReserve(after, preset);
                    if (decision is not null)
                        return decision;
                }
            }

            // A model whose only replicas are Batch presets is intentionally not auto-started.
            if (candidates.Count > 0
                && candidates.All(c => c.Preset.AdmissionClass == ModelAdmissionClass.Batch
                    && (c.Instance.Status != ServerStatus.Running || c.Instance.ActivePresetId != c.Preset.Id)))
            {
                throw new ModelUnavailableException(
                    request.ModelName ?? targetPreset!.Name,
                    $"Model '{request.ModelName ?? targetPreset!.Name}' is batch-only; start it from the dashboard first.");
            }

            // 2c. Every replica was full, unavailable, or failed to start — use the explicit
            // fallback chain (if one is configured) as the last resort.
            bool primaryUnavailable = candidates.Count == 0
                || candidates.All(c => c.Instance.Status == ServerStatus.Error);
            var (fallbackDecision, waitForFallback) = await TryFallbackChainAsync(request, targetPreset!, primaryUnavailable, cancellationToken);
            if (fallbackDecision is not null || waitForFallback)
                return fallbackDecision;

            if (candidates.Count == 0)
                throw new ModelUnavailableException(request.ModelName ?? targetPreset!.Name);

            // Every candidate was refused by memory admission and none is starting/serving.
            if (memoryRejected is not null)
                throw memoryRejected;

            // The loop's last status read can still be stale: a start it just kicked off can crash
            // before this request reaches the queue, and the queue only wakes on ServerAvailable.
            // Re-read the replicas and fail fast when every one is genuinely in Error instead of
            // leaving the client blocked until the queue timeout.
            if (await AllCandidatesFailedAsync(candidates))
            {
                var modelName = request.ModelName ?? targetPreset!.Name;
                throw new ModelUnavailableException(modelName,
                    $"Model '{modelName}' is unavailable: all replicas failed to start.");
            }

            return null; // queue: a higher-priority replica is starting or at capacity
        }

        // 3. No model was named — round-robin any healthy server that matches the modality.
        var allInstances = _serverManager.GetAllInstances();
        var healthyInstances = allInstances
            .Where(s => s.IsEnabled && s.Status == ServerStatus.Running && s.IsHealthy && ModalityOf(s) == request.Modality)
            .ToList();

        if (healthyInstances.Count > 0)
        {
            for (int i = 0; i < healthyInstances.Count; i++)
            {
                var instance = healthyInstances[(_roundRobinIndex + i) % healthyInstances.Count];
                var preset = await GetActivePresetAsync(instance, cancellationToken);
                var decision = TryReserve(instance, preset);
                if (decision is not null)
                {
                    _roundRobinIndex += i + 1;
                    return decision;
                }
            }
        }

        // 4. Still nothing — try starting any idle server with a valid preset.
        var idleInstances = allInstances
            .Where(s => s.IsEnabled && (s.Status == ServerStatus.Idle || s.Status == ServerStatus.Error) && ModalityOf(s) == request.Modality)
            .ToList();

        foreach (var instance in idleInstances)
        {
            if (await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken))
            {
                var startedInstance = await GetInstanceAsync(instance.Id, cancellationToken);
                if (startedInstance?.Status == ServerStatus.Running && startedInstance.IsHealthy)
                {
                    var preset = await GetActivePresetAsync(startedInstance, cancellationToken);
                    var decision = TryReserve(startedInstance, preset);
                    if (decision is not null)
                        return decision;
                }
            }
        }

        return null;
    }

    private sealed record ReplicaCandidate(ServerInstance Instance, ModelPreset Preset);

    /// <summary>
    /// Re-reads replica statuses (the snapshots taken for the routing walk predate any cold start
    /// this request triggered) and reports whether every replica is now in
    /// <see cref="ServerStatus.Error"/>. At least one replica must exist.
    /// </summary>
    private async Task<bool> AllCandidatesFailedAsync(IReadOnlyList<ReplicaCandidate> candidates)
    {
        if (candidates.Count == 0)
            return false;

        var fresh = await _serverManager.GetAllInstancesAsync();
        var statuses = fresh.ToDictionary(i => i.Id, i => i.Status);
        return candidates.All(c => statuses.TryGetValue(c.Instance.Id, out var status)
            ? status == ServerStatus.Error
            : c.Instance.Status == ServerStatus.Error);
    }

    /// <summary>
    /// Orders a model's replicas: lower <see cref="ServerInstance.Priority"/> first, then least
    /// in-flight requests, then a rotating start point so equal replicas share cold starts.
    /// </summary>
    private async Task<List<ReplicaCandidate>> BuildCandidatesAsync(IReadOnlyList<ModelPreset> presets, CancellationToken ct)
    {
        var instances = _serverManager.GetAllInstances();
        var candidates = new List<ReplicaCandidate>(presets.Count);
        foreach (var preset in presets)
        {
            var instance = instances.FirstOrDefault(i => i.Id == preset.ServerInstanceId)
                ?? await GetInstanceAsync(preset.ServerInstanceId, ct);
            if (instance is { IsEnabled: true })
                candidates.Add(new ReplicaCandidate(instance, preset));
        }

        int count = candidates.Count;
        return candidates
            .Select((candidate, index) => (candidate, index))
            .OrderBy(x => x.candidate.Preset.Priority ?? x.candidate.Instance.Priority)
            .ThenBy(x => _concurrencyLimiter.InFlight(x.candidate.Instance.Id))
            .ThenBy(x => (x.index + _roundRobinIndex) % Math.Max(count, 1))
            .Select(x => x.candidate)
            .ToList();
    }

    /// <summary>
    /// Walks <paramref name="primary"/>'s fallback chain (cycle-guarded, skipping presets the
    /// caller's API key can't use and presets hosted on the primary's own server instance — that
    /// instance is already busy with or (re)starting the primary). A fallback that is already
    /// loaded and has a free slot is always taken (overflow). One that would need starting or a
    /// model swap is only used when the primary is unavailable: its start is kicked off and the
    /// request is retargeted at it so the queue waits for the fallback instead of the dead
    /// primary (<c>WaitForFallback</c>). On success, <see cref="RouteRequest.PresetId"/> is
    /// retargeted too, so stats and logs are attributed to the preset that actually served it.
    /// </summary>
    private async Task<(RouteDecision? Decision, bool WaitForFallback)> TryFallbackChainAsync(
        RouteRequest request, ModelPreset primary, bool primaryUnavailable, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { primary.Id };
        var nextId = primary.FallbackPresetId;

        while (nextId is Guid id && visited.Add(id))
        {
            var fallback = await _context.ModelPresets.FindAsync([id], cancellationToken);
            if (fallback is null)
                break;
            nextId = fallback.FallbackPresetId;

            if (!fallback.IsModelAvailable)
                continue;
            if (fallback.ServerInstanceId == primary.ServerInstanceId || !_apiKeyContext.IsModelAllowed(fallback.Id))
                continue;

            var instance = await GetInstanceAsync(fallback.ServerInstanceId, cancellationToken);
            if (instance is null || !instance.IsEnabled || ModalityOf(instance) != request.Modality)
                continue;

            if (instance.Status == ServerStatus.Running && instance.IsHealthy && instance.ActivePresetId == fallback.Id)
            {
                var decision = TryReserve(instance, fallback);
                if (decision is not null)
                {
                    request.PresetId = fallback.Id;
                    return (decision, false);
                }
                continue;
            }

            if (!primaryUnavailable || instance.Status == ServerStatus.Error)
                continue;

            var ready = await EnsureInstanceServesPresetAsync(instance, fallback, cancellationToken);
            request.PresetId = fallback.Id;
            request.CandidatePresetIds.Add(fallback.Id);
            return (ready is null ? null : TryReserve(ready, fallback), true);
        }

        return (null, false);
    }

    /// <summary>
    /// Resolves every ModelPreset a request targets: an explicit PresetId, else all presets
    /// matching the model name/alias (a replica pool across servers). Empty when nothing matches.
    /// </summary>
    private async Task<List<ModelPreset>> FilterAvailableNodesAsync(
        List<ModelPreset> presets, string? requestedModel, CancellationToken ct)
    {
        if (presets.Count == 0 || _remoteConnector is null)
            return presets;

        var serverIds = presets.Select(p => p.ServerInstanceId).Distinct().ToList();
        var servers = await _context.ServerInstances.AsNoTracking()
            .Where(s => serverIds.Contains(s.Id))
            .Select(s => new { s.Id, s.AgentId })
            .ToDictionaryAsync(s => s.Id, s => s.AgentId, ct);
        var unavailableAgentIds = new HashSet<Guid>();
        foreach (var preset in presets)
        {
            if (servers.TryGetValue(preset.ServerInstanceId, out var agentId)
                && agentId is { } id && !_remoteConnector.IsAgentOnline(id))
                unavailableAgentIds.Add(id);
        }
        if (unavailableAgentIds.Count == 0)
            return presets;

        var agents = await _context.RemoteAgents.AsNoTracking()
            .Where(a => unavailableAgentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);
        var available = presets.Where(p =>
            !servers.TryGetValue(p.ServerInstanceId, out var agentId)
            || agentId is not { } id
            || _remoteConnector.IsAgentOnline(id)).ToList();
        if (available.Count > 0)
            return available;

        // Pick the most relevant reason for the requested model.
        var firstAgent = agents.Values.FirstOrDefault();
        var reason = firstAgent switch
        {
            null => "its node is offline",
            { HandoffCompletedAt: not null } =>
                $"node '{firstAgent.Name}' is on standby (moved to {firstAgent.HandoffTargetName ?? firstAgent.HandoffTargetUrl ?? "another router"})",
            { HandoffStartedAt: not null } =>
                $"node '{firstAgent.Name}' is moving to {firstAgent.HandoffTargetName ?? firstAgent.HandoffTargetUrl ?? "another router"}",
            _ => $"node '{firstAgent.Name}' is offline",
        };
        // If there are multiple unavailable nodes, mention the count so the message is accurate.
        if (agents.Count > 1)
            reason += $" (and {agents.Count - 1} other unavailable node(s))";
        var model = string.IsNullOrWhiteSpace(requestedModel) ? presets[0].Name : requestedModel;
        throw new ModelUnavailableException(model, $"Model '{model}' is unavailable: {reason}.");
    }

    private async Task<List<ModelPreset>> ResolveTargetPresetsAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        if (request.PresetId.HasValue)
        {
            var preset = await _context.ModelPresets.FindAsync([request.PresetId.Value], cancellationToken);
            if (preset is null)
            {
                request.CandidatePresetIds.Clear();
                return new List<ModelPreset>();
            }

            // The handler resolves a preset from the model name and passes its Id. Treat that as a
            // name hint: include every preset with the same name so per-preset priority can pick
            // the right replica instead of being pinned to the first one.
            var all = await _context.ModelPresets.ToListAsync(cancellationToken);
            var replicas = all.Where(p => p.Name == preset.Name).ToList();
            var result = replicas.Count > 0 ? replicas : new List<ModelPreset> { preset };
            request.CandidatePresetIds.Clear();
            request.CandidatePresetIds.UnionWith(result.Select(p => p.Id));
            return result;
        }

        if (!string.IsNullOrWhiteSpace(request.ModelName))
        {
            var presets = await _context.ModelPresets.ToListAsync(cancellationToken);
            var result = ModelAliasMatcher.ResolveAll(presets, request.ModelName).ToList();
            request.CandidatePresetIds.Clear();
            request.CandidatePresetIds.UnionWith(result.Select(p => p.Id));
            return result;
        }

        request.CandidatePresetIds.Clear();
        return new List<ModelPreset>();
    }

    /// <summary>
    /// Ensures the given instance is running the requested preset's model, (re)starting it if
    /// needed. Returns the instance immediately if it's already running the correct model and
    /// healthy. Otherwise kicks off a start/restart in the background (model loading can take a
    /// while) and returns null so the caller queues the request until the instance comes up.
    /// </summary>
    private async Task<ServerInstance?> EnsureInstanceServesPresetAsync(ServerInstance instance, ModelPreset? targetPreset, CancellationToken cancellationToken)
    {
        // No specific model resolved for this request — any running, healthy instance will do.
        if (targetPreset is null)
        {
            if (instance.Status == ServerStatus.Running && instance.IsHealthy)
                return instance;

            if (instance.Status == ServerStatus.Idle || instance.Status == ServerStatus.Error)
            {
                if (await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken))
                {
                    var started = await GetInstanceAsync(instance.Id, cancellationToken);
                    if (started?.Status == ServerStatus.Running && started.IsHealthy)
                        return started;
                }
            }

            return null;
        }

        // Already running the requested model — use it directly.
        if (instance.Status == ServerStatus.Running && instance.IsHealthy && instance.ActivePresetId == targetPreset.Id)
            return instance;

        // Running, but a DIFFERENT model is loaded — stop it and restart with the correct preset.
        if (instance.Status == ServerStatus.Running && instance.ActivePresetId != targetPreset.Id)
        {
            await _serverManager.RestartWithPresetAsync(instance.Id, targetPreset.Id, cancellationToken);
            return null; // restart runs in the background — caller should queue/retry
        }

        // Idle/errored — activate the requested preset and start it.
        if (instance.Status == ServerStatus.Idle || instance.Status == ServerStatus.Error)
        {
            if (instance.ActivePresetId != targetPreset.Id)
            {
                instance.ActivePresetId = targetPreset.Id;
                await _context.SaveChangesAsync(cancellationToken);
            }

            await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken);
        }

        // Starting/Stopping (already in flight, possibly from the branches above) — wait it out.
        return null;
    }

    public async Task AddRuleAsync(RoutingRule rule)
    {
        _context.RoutingRules.Add(rule);
        await _context.SaveChangesAsync();
    }

    public void AddRule(RoutingRule rule)
    {
        _context.RoutingRules.Add(rule);
        _context.SaveChanges();
    }

    public async Task<bool> RemoveRuleAsync(Guid ruleId)
    {
        var rule = await _context.RoutingRules.FindAsync(ruleId);
        if (rule is null) return false;

        _context.RoutingRules.Remove(rule);
        await _context.SaveChangesAsync();
        return true;
    }

    public bool RemoveRule(Guid ruleId)
    {
        var rule = _context.RoutingRules.Find(ruleId);
        if (rule is null) return false;

        _context.RoutingRules.Remove(rule);
        _context.SaveChanges();
        return true;
    }

    public async Task<IReadOnlyList<RoutingRule>> GetRulesAsync()
    {
        var rules = await _context.RoutingRules.OrderBy(r => r.Priority).ToListAsync();
        return rules.AsReadOnly();
    }

    public IReadOnlyList<RoutingRule> GetRules()
    {
        return _context.RoutingRules.OrderBy(r => r.Priority).ToList().AsReadOnly();
    }

    /// <summary>
    /// Reserves one parallel-request slot on <paramref name="instance"/>, returning a
    /// <see cref="RouteDecision"/> the caller disposes when the request finishes, or null if the
    /// instance is already at its capacity (caller should queue). Only instances whose provider
    /// reports slot capacity (<see cref="IServerCapacityProvider"/> — llama.cpp, Strata) are
    /// gated — other engines manage their own parallelism and always get a no-op lease.
    ///
    /// Capacity is taken from the live server (its reported <c>total_slots</c>) when
    /// known, else the preset's <see cref="ModelPreset.Parallel"/> when positive, else
    /// <see cref="GatewaySettings.DefaultParallelSlots"/>.
    /// </summary>
    private RouteDecision? TryReserve(ServerInstance instance, ModelPreset? preset)
    {
        var provider = _serverManager.GetProvider(instance.Id);
        if (provider is not IServerCapacityProvider)
            return new RouteDecision { Server = instance, Lease = ServerConcurrencyLimiter.NoopLease };

        // Context-aware queuing: hold the request (return null → caller queues) while the
        // server's KV cache is (almost) full and it already has work in flight.
        if (LlamaSlotCapacity.ShouldHoldForContext(provider, _settings, _concurrencyLimiter.InFlight(instance.Id)))
            return null;

        int capacity = LlamaSlotCapacity.Resolve(provider, preset, _settings.DefaultParallelSlots);

        var lease = _concurrencyLimiter.TryAcquire(instance.Id, capacity);
        return lease is null ? null : new RouteDecision { Server = instance, Lease = lease };
    }

    private async Task<ModelPreset?> GetActivePresetAsync(ServerInstance instance, CancellationToken cancellationToken)
    {
        if (!instance.ActivePresetId.HasValue)
            return null;

        return await _context.ModelPresets.FindAsync([instance.ActivePresetId.Value], cancellationToken);
    }

    private bool Matches(RoutingRule rule, RouteRequest request)
    {
        if (rule.ModelName is not null && !string.Equals(rule.ModelName, request.ModelName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (rule.PresetId.HasValue && rule.PresetId.Value != request.PresetId)
            return false;

        if (rule.BackendType.HasValue && rule.BackendType.Value != request.PreferredBackend)
            return false;

        return true;
    }

    /// <summary>What <paramref name="instance"/>'s engine generates (everything is text when no catalog was given).</summary>
    private EngineModality ModalityOf(ServerInstance instance) =>
        _engines?.ModalityOf(instance.Engine) ?? EngineModality.Text;

    private Task<ServerInstance?> GetInstanceAsync(Guid instanceId, CancellationToken ct = default)
    {
        var health = _serverManager.GetHealthAsync(instanceId);
        return health;
    }
}