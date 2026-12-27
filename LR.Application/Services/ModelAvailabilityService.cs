using System.Collections.Concurrent;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Application.Agents;
using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>One unavailable preset path entry reported by health.</summary>
public sealed record UnavailableModelInfo(string Name, string Server, string Path, string Reason);

/// <summary>Latest model availability state for health and UI.</summary>
public sealed record ModelAvailabilitySnapshot(
    int PresetsAvailable,
    int PresetsUnavailable,
    int LibraryModelsMissing,
    IReadOnlyList<UnavailableModelInfo> Unavailable,
    DateTimeOffset CheckedAt);

/// <summary>
/// Generic availability probing for every configured model path. Local paths are probed on this
/// host with <see cref="LR.Core.Services.ModelPathProbe"/>; paths for servers/models on an online
/// agent are batched through the existing agent path-check message. Unavailable is sticky: health
/// and periodic checks may mark a model unavailable, but only a manual scan (restoreMissing=true)
/// marks it available again.
/// </summary>
public sealed class ModelAvailabilityService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentConnectionManager _connections;
    private readonly ILogger<ModelAvailabilityService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile ModelAvailabilitySnapshot? _cached;

    public ModelAvailabilityService(
        IServiceScopeFactory scopeFactory,
        AgentConnectionManager connections,
        ILogger<ModelAvailabilityService> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _logger = logger;
    }

    /// <summary>
    /// Returns the latest cached snapshot if it is younger than <paramref name="maxAge"/>;
    /// otherwise starts a check and waits up to <paramref name="wait"/>. On timeout the last
    /// snapshot (or the persisted DB state) is returned so health stays responsive.
    /// </summary>
    public async Task<ModelAvailabilitySnapshot> EnsureFreshAsync(
        TimeSpan maxAge, TimeSpan wait, CancellationToken ct = default)
    {
        var snapshot = _cached;
        if (snapshot is not null && DateTimeOffset.UtcNow - snapshot.CheckedAt <= maxAge)
            return snapshot;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            return await CheckAllAsync(manual: false, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return snapshot ?? await ReadSnapshotAsync(ct);
        }
    }

    /// <summary>
    /// Probes all configured model paths and updates ModelPreset availability and LocalModel
    /// Ready/Missing states. With <paramref name="manual"/> false an unavailable path stays
    /// unavailable even if it is reachable again; manual=true is the user's rescan/restore path.
    /// </summary>
    public async Task<ModelAvailabilitySnapshot> CheckAllAsync(bool manual, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();

            var presets = await db.ModelPresets.Include(p => p.ServerInstance).ToListAsync(ct);
            var models = await db.LocalModels.ToListAsync(ct);

            // Collect every filesystem path once, grouped by the machine that owns it (null = router host).
            var localPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var agentPaths = new Dictionary<Guid, HashSet<string>>();

            void AddPath(Guid? agentId, string path)
            {
                foreach (var candidate in ModelPathProbe.ExpandPaths(path))
                {
                    if (agentId is { } id)
                    {
                        if (!agentPaths.TryGetValue(id, out var set))
                            agentPaths[id] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(candidate);
                    }
                    else
                    {
                        localPaths.Add(candidate);
                    }
                }
            }

            foreach (var preset in presets)
            {
                var agentId = preset.ServerInstance?.AgentId;
                foreach (var path in PresetPaths(preset))
                    AddPath(agentId, path);
            }
            foreach (var model in models)
                AddPath(model.AgentId, model.FilePath);

            var localResults = new ConcurrentDictionary<string, PathProbeResult>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(localPaths,
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (path, token) =>
                {
                    try
                    {
                        localResults[path] = await ModelPathProbe.ProbeAsync(path, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        localResults[path] = PathProbeResult.Fail(ex.Message);
                    }
                });

            // Agent-hosted paths: only update when the agent is online and answered. An offline
            // agent is an agent/server availability problem, not proof the file vanished.
            var agentResults = new Dictionary<Guid, Dictionary<string, PathProbeResult>>();
            foreach (var (agentId, paths) in agentPaths)
            {
                if (_connections.GetConnection(agentId) is null)
                    continue;
                List<LR.Core.Agents.AgentPathStatus>? report;
                try
                {
                    report = await _connections.CheckPathsAsync(agentId, paths, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Could not check model paths on agent {AgentId}.", agentId);
                    continue;
                }
                if (report is null)
                    continue;
                var byPath = report.ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
                var map = new Dictionary<string, PathProbeResult>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in paths)
                {
                    map[path] = byPath.TryGetValue(path, out var status) && status.Exists
                        ? PathProbeResult.Ok
                        : PathProbeResult.Fail("Path not accessible on the agent");
                }
                agentResults[agentId] = map;
            }

            PathProbeResult? CheckPath(Guid? agentId, string path)
            {
                var shards = ModelPathProbe.ExpandPaths(path);
                if (shards.Count == 0)
                    return null;
                foreach (var shard in shards)
                {
                    if (agentId is { } id)
                    {
                        if (!agentResults.TryGetValue(id, out var map))
                            return null; // unknown: agent offline/not answered
                        if (!map.TryGetValue(shard, out var r))
                            return PathProbeResult.Fail("Path not accessible on the agent");
                        if (!r.Available) return r;
                    }
                    else
                    {
                        if (!localResults.TryGetValue(shard, out var r))
                            return PathProbeResult.Fail("Path was not checked");
                        if (!r.Available) return r;
                    }
                }
                return PathProbeResult.Ok;
            }

            var now = DateTimeOffset.UtcNow;
            var changed = false;
            var unavailable = new List<UnavailableModelInfo>();

            foreach (var preset in presets)
            {
                var agentId = preset.ServerInstance?.AgentId;
                var paths = PresetPaths(preset);
                if (paths.Count == 0)
                {
                    const string noPath = "No model path configured.";
                    if (preset.IsModelAvailable || preset.ModelUnavailableReason != noPath)
                    {
                        preset.IsModelAvailable = false;
                        preset.ModelUnavailableReason = noPath;
                        changed = true;
                    }
                    preset.ModelAvailabilityCheckedAt = now;
                    unavailable.Add(new UnavailableModelInfo(
                        preset.Name, preset.ServerInstance?.Name ?? "?", preset.ModelPath, noPath));
                    continue;
                }

                PathProbeResult? result = PathProbeResult.Ok; // null = unknown (offline agent)
                string? failedPath = null;
                foreach (var path in paths)
                {
                    var shards = ModelPathProbe.ExpandPaths(path);
                    if (shards.Count == 0) continue;
                    var check = CheckPath(agentId, path);
                    if (check is null)
                    {
                        result = null;
                        break;
                    }
                    if (!check.Available)
                    {
                        result = check;
                        failedPath = shards[0];
                        break;
                    }
                }

                if (result is null)
                    continue; // agent offline or did not answer: leave availability as-is

                if (!result.Available)
                {
                    var reason = (failedPath is null ? "" : failedPath + ": ") + (result.Reason ?? "Path unavailable");
                    if (preset.IsModelAvailable || preset.ModelUnavailableReason != reason)
                    {
                        preset.IsModelAvailable = false;
                        preset.ModelUnavailableReason = reason;
                        changed = true;
                    }
                    preset.ModelAvailabilityCheckedAt = now;
                    unavailable.Add(new UnavailableModelInfo(
                        preset.Name, preset.ServerInstance?.Name ?? "?", failedPath ?? preset.ModelPath, reason));
                }
                else if (preset.IsModelAvailable || manual)
                {
                    if (!preset.IsModelAvailable || preset.ModelUnavailableReason is not null)
                        changed = true;
                    preset.IsModelAvailable = true;
                    preset.ModelUnavailableReason = null;
                    preset.ModelAvailabilityCheckedAt = now;
                }
                else
                {
                    // Sticky: remain unavailable until the user scans; just record the check time.
                    preset.ModelAvailabilityCheckedAt = now;
                    unavailable.Add(new UnavailableModelInfo(
                        preset.Name, preset.ServerInstance?.Name ?? "?", preset.ModelPath,
                        preset.ModelUnavailableReason ?? "Model path unavailable"));
                }
            }

            foreach (var model in models.Where(m => m.Status is ModelStatus.Ready or ModelStatus.Missing))
            {
                var shards = ModelPathProbe.ExpandPaths(model.FilePath);
                if (shards.Count == 0) continue;
                var agentId = model.AgentId;
                PathProbeResult result = PathProbeResult.Ok;
                foreach (var path in shards)
                {
                    if (agentId is { } id)
                    {
                        if (!agentResults.TryGetValue(id, out var map)) { result = PathProbeResult.Ok; break; }
                        if (!map.TryGetValue(path, out var r) || !r.Available)
                        {
                            result = r ?? PathProbeResult.Fail("Path not accessible on the agent");
                            break;
                        }
                    }
                    else
                    {
                        if (!localResults.TryGetValue(path, out var r) || !r.Available)
                        {
                            result = r ?? PathProbeResult.Fail("Path was not checked");
                            break;
                        }
                    }
                }
                if (agentId is { } unknownId && !agentResults.ContainsKey(unknownId))
                    continue;

                if (!result.Available)
                {
                    var reason = result.Reason ?? "Path unavailable";
                    if (model.Status != ModelStatus.Missing || model.StatusMessage != reason)
                    {
                        model.Status = ModelStatus.Missing;
                        model.StatusMessage = reason;
                        changed = true;
                    }
                }
                else if (model.Status != ModelStatus.Missing || manual)
                {
                    if (model.Status != ModelStatus.Ready || model.StatusMessage is not null)
                        changed = true;
                    model.Status = ModelStatus.Ready;
                    model.StatusMessage = null;
                    model.LastVerifiedAt = now;
                }
            }

            if (changed)
                await db.SaveChangesAsync(ct);

            var snapshot = new ModelAvailabilitySnapshot(
                PresetsAvailable: presets.Count(p => p.IsModelAvailable),
                PresetsUnavailable: presets.Count(p => !p.IsModelAvailable),
                LibraryModelsMissing: models.Count(m => m.Status == ModelStatus.Missing),
                Unavailable: unavailable.OrderBy(u => u.Server).ThenBy(u => u.Name).ToList(),
                CheckedAt: now);
            SetCached(snapshot);
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads the persisted availability state without touching any files.</summary>
    public async Task<ModelAvailabilitySnapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var presets = await db.ModelPresets.Include(p => p.ServerInstance).AsNoTracking().ToListAsync(ct);
        var models = await db.LocalModels.AsNoTracking().ToListAsync(ct);
        var unavailable = presets.Where(p => !p.IsModelAvailable)
            .Select(p => new UnavailableModelInfo(
                p.Name, p.ServerInstance?.Name ?? "?", p.ModelPath,
                p.ModelUnavailableReason ?? "Model path unavailable"))
            .OrderBy(u => u.Server).ThenBy(u => u.Name).ToList();
        return new ModelAvailabilitySnapshot(
            presets.Count(p => p.IsModelAvailable),
            presets.Count(p => !p.IsModelAvailable),
            models.Count(m => m.Status == ModelStatus.Missing),
            unavailable,
            presets.Select(p => p.ModelAvailabilityCheckedAt).Where(t => t.HasValue).DefaultIfEmpty()
                .Max() ?? DateTimeOffset.MinValue);
    }

    private void SetCached(ModelAvailabilitySnapshot snapshot)
    {
        _cached = snapshot;
    }

    private static IReadOnlyList<string> PresetPaths(ModelPreset preset)
    {
        var paths = new List<string>();
        void Add(string? value)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !ModelPathProbe.IsRemoteUrl(trimmed))
                paths.Add(trimmed!);
        }
        Add(preset.ModelPath);
        Add(preset.SpecDraftModel);
        Add(preset.Mmproj);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
