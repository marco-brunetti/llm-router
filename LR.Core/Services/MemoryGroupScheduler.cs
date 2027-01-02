using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Keeps the servers of a <see cref="MemoryGroup"/> within its device-VRAM budget and checks the
/// target node's host-RAM budget: before a server loads a preset, least-recently-used servers in
/// the same group that have no requests in flight are stopped until the estimated/measured
/// footprints fit. Servers that are starting, busy, or running a
/// <see cref="ModelPreset.KeepLoaded"/> preset are never evicted.
///
/// Device and host footprints are tracked separately: device uses the larger of the derived
/// estimate and the fresh measured VRAM from <see cref="ServerMemoryStats"/>; host uses the
/// larger of the derived host estimate and fresh measured RSS. Host telemetry comes from the
/// newest <see cref="NodeTelemetrySample"/> for the target agent (within the configured max age).
/// Unknown/stale telemetry falls back to estimates (device always; host check skipped).
/// </summary>
public class MemoryGroupScheduler
{
    private const long Mb = 1024L * 1024L;

    /// <summary>
    /// Serializes make-room decisions process-wide, so two servers starting at once can't both
    /// count the same free memory. Held by the caller until the starting server is marked
    /// <see cref="ServerStatus.Starting"/> — from then on it counts as loaded for the next one.
    /// </summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly LRDbContext _context;
    private readonly IServerConcurrencyLimiter _limiter;
    private readonly Func<string, long?> _fileSize;
    private readonly GatewaySettings _settings;

    public MemoryGroupScheduler(
        LRDbContext context,
        IServerConcurrencyLimiter limiter,
        Func<string, long?>? fileSize = null,
        GatewaySettings? settings = null)
    {
        _context = context;
        _limiter = limiter;
        _fileSize = fileSize ?? PresetMemoryEstimator.FileSizeOnDisk;
        _settings = settings ?? new GatewaySettings();
    }

    public sealed record Result(
        IReadOnlyList<ServerInstance> Evicted,
        long DeviceNeededBytes,
        long DeviceUsedBytes,
        long DeviceBudgetBytes,
        long HostNeededBytes,
        long HostUsedBytes,
        long HostBudgetBytes,
        bool HostMeasured,
        bool Managed,
        IDisposable Lock) : IDisposable
    {
        public bool DeviceFits => !Managed || DeviceUsedBytes + DeviceNeededBytes <= DeviceBudgetBytes;
        public bool HostFits => !HostMeasured || HostUsedBytes + HostNeededBytes <= HostBudgetBytes;
        public bool Fits => DeviceFits && HostFits;

        // Backwards-compatible aliases for the device budget.
        public long NeededBytes => DeviceNeededBytes;
        public long UsedBytes => DeviceUsedBytes;
        public long BudgetBytes => DeviceBudgetBytes;

        public void Dispose() => Lock.Dispose();
    }

    /// <summary>
    /// Makes room for <paramref name="starting"/> to load <paramref name="preset"/>, calling
    /// <paramref name="stop"/> for each evicted server. The caller must dispose the result once
    /// the starting server's status is persisted. Servers with no group (or a group with no
    /// budget) return immediately with nothing evicted and <see cref="Result.Managed"/> false.
    /// </summary>
    public async Task<Result> MakeRoomAsync(
        ServerInstance starting, ModelPreset preset, Func<Guid, CancellationToken, Task> stop, CancellationToken cancellationToken)
    {
        var none = new Result([], 0, 0, 0, 0, 0, 0, false, false, NoopLock.Instance);
        if (string.IsNullOrWhiteSpace(starting.MemoryGroup))
            return none;

        var group = await _context.MemoryGroups.FindAsync([starting.MemoryGroup], cancellationToken);
        if (group is not { BudgetMb: > 0 })
            return none;

        await Gate.WaitAsync(cancellationToken);
        var releaser = new GateLock();
        try
        {
            var settings = _settings;
            var now = DateTimeOffset.UtcNow;
            var maxAge = TimeSpan.FromSeconds(Math.Max(1, settings.MemoryGuardTelemetryMaxAgeSeconds));
            long reserveDevice = settings.MemoryGuardMode == MemoryGuardMode.Off
                ? 0
                : Math.Max(0, settings.MemoryGuardDeviceReserveMb) * Mb;
            long deviceBudget = Math.Max(0, group.BudgetMb * Mb - reserveDevice);
            long reserveHost = Math.Max(0, settings.MemoryGuardHostReserveMb) * Mb;

            var needed = await EstimateBreakdownAsync(preset, cancellationToken);

            // Everything else in the group that holds (or is about to hold) device/host memory.
            // The starting server itself is excluded: a model swap frees its current footprint.
            var loaded = await _context.ServerInstances
                .Where(s => s.MemoryGroup == starting.MemoryGroup && s.Id != starting.Id)
                .Where(s => s.Status == ServerStatus.Running || s.Status == ServerStatus.Starting || s.Status == ServerStatus.Reconnecting)
                .ToListAsync(cancellationToken);

            // Host RAM is shared by the whole node, not just one device group.
            var nodeServers = new List<ServerInstance>();
            if (settings.MemoryGuardMode != MemoryGuardMode.Off && starting.AgentId is Guid targetAgentId)
            {
                nodeServers = await _context.ServerInstances
                    .Where(s => s.AgentId == targetAgentId && s.Id != starting.Id)
                    .Where(s => s.Status == ServerStatus.Running || s.Status == ServerStatus.Starting || s.Status == ServerStatus.Reconnecting)
                    .ToListAsync(cancellationToken);
            }

            var serverIds = loaded.Select(s => s.Id)
                .Concat(nodeServers.Select(s => s.Id))
                .Distinct()
                .ToList();
            var stats = (await _context.ServerMemoryStats.AsNoTracking()
                    .Where(s => serverIds.Contains(s.ServerInstanceId))
                    .ToListAsync(cancellationToken))
                .ToDictionary(s => s.ServerInstanceId);

            var groupFootprints = new Dictionary<Guid, (long Device, long Host)>();
            foreach (var server in loaded)
            {
                var active = await GetActivePresetAsync(server, cancellationToken);
                var estimate = active is null
                    ? new PresetMemoryEstimate(0, 0, false, false, false)
                    : await EstimateBreakdownAsync(active, cancellationToken);
                var measured = FreshMeasurement(stats, server.Id, server.ActivePresetId, now, maxAge);
                var device = Math.Max(estimate.DeviceBytes, measured?.MeasuredVramBytes ?? 0);
                var host = Math.Max(estimate.HostBytes, measured?.MeasuredRssBytes ?? 0);
                groupFootprints[server.Id] = (device, host);
            }

            var nodeHostFootprints = new Dictionary<Guid, long>();
            foreach (var server in nodeServers)
            {
                if (groupFootprints.TryGetValue(server.Id, out var known))
                {
                    nodeHostFootprints[server.Id] = known.Host;
                    continue;
                }

                var active = await GetActivePresetAsync(server, cancellationToken);
                var estimate = active is null
                    ? new PresetMemoryEstimate(0, 0, false, false, false)
                    : await EstimateBreakdownAsync(active, cancellationToken);
                var measured = FreshMeasurement(stats, server.Id, server.ActivePresetId, now, maxAge);
                nodeHostFootprints[server.Id] = Math.Max(estimate.HostBytes, measured?.MeasuredRssBytes ?? 0);
            }

            bool hostMeasured = false;
            long hostBudget = 0;
            long hostBaselineOther = 0;
            if (settings.MemoryGuardMode != MemoryGuardMode.Off && starting.AgentId is Guid agentId)
            {
                var telemetry = await _context.NodeTelemetrySamples.AsNoTracking()
                    .Where(s => s.AgentId == agentId)
                    .OrderByDescending(s => s.Timestamp)
                    .ThenByDescending(s => s.Id)
                    .FirstOrDefaultAsync(cancellationToken);
                if (telemetry is { MemoryTotalBytes: > 0, MemoryUsedBytes: { } used } && telemetry.Timestamp >= now - maxAge)
                {
                    hostMeasured = true;
                    hostBudget = Math.Max(0, telemetry.MemoryTotalBytes!.Value - reserveHost);
                    long knownOnNode = nodeHostFootprints.Values.Sum();
                    hostBaselineOther = Math.Max(0, used - knownOnNode);
                }
            }

            var remaining = loaded.Select(s => s.Id).ToHashSet();
            var pinned = new HashSet<Guid>();
            foreach (var server in loaded)
            {
                var active = await GetActivePresetAsync(server, cancellationToken);
                if (active is { KeepLoaded: true })
                    pinned.Add(server.Id);
            }

            long CurrentDeviceUsed() => loaded
                .Where(s => remaining.Contains(s.Id))
                .Sum(s => groupFootprints[s.Id].Device);

            long CurrentHostUsed()
            {
                if (!hostMeasured)
                    return 0;
                long hostServers = nodeServers
                    .Where(s => !groupFootprints.ContainsKey(s.Id) || remaining.Contains(s.Id))
                    .Sum(s => nodeHostFootprints[s.Id]);
                return Math.Max(0, hostBaselineOther + hostServers);
            }

            bool DeviceOk() => CurrentDeviceUsed() + needed.DeviceBytes <= deviceBudget;
            bool HostOk() => !hostMeasured || CurrentHostUsed() + needed.HostBytes <= hostBudget;

            var evicted = new List<ServerInstance>();
            var candidates = loaded
                .Where(s => s.Status == ServerStatus.Running && _limiter.InFlight(s.Id) == 0 && !pinned.Contains(s.Id))
                .OrderBy(s => _limiter.LastActivity(s.Id) ?? DateTimeOffset.MinValue)
                .ToList();

            foreach (var victim in candidates)
            {
                if (DeviceOk() && HostOk())
                    break;

                try
                {
                    await stop(victim.Id, cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    continue; // couldn't stop it — its memory stays counted; try the next one
                }
                remaining.Remove(victim.Id);
                evicted.Add(victim);
            }

            long deviceUsed = CurrentDeviceUsed();
            long hostUsed = CurrentHostUsed();
            return new Result(
                evicted,
                needed.DeviceBytes,
                deviceUsed,
                deviceBudget,
                needed.HostBytes,
                hostUsed,
                hostBudget,
                hostMeasured,
                Managed: true,
                releaser);
        }
        catch
        {
            releaser.Dispose();
            throw;
        }
    }

    private static ServerMemoryStats? FreshMeasurement(
        IReadOnlyDictionary<Guid, ServerMemoryStats> stats,
        Guid serverId,
        Guid? activePresetId,
        DateTimeOffset now,
        TimeSpan maxAge)
    {
        if (!stats.TryGetValue(serverId, out var sample))
            return null;
        if (sample.MeasuredAt < now - maxAge)
            return null;
        // A measurement taken while another preset was loaded does not describe the current one.
        if (activePresetId is Guid presetId && sample.PresetId != presetId)
            return null;
        return sample;
    }

    private async Task<ModelPreset?> GetActivePresetAsync(ServerInstance server, CancellationToken cancellationToken)
    {
        return server.ActivePresetId is Guid id
            ? await _context.ModelPresets.FindAsync([id], cancellationToken)
            : null;
    }

    public async Task<PresetMemoryEstimate> EstimateBreakdownAsync(ModelPreset preset, CancellationToken cancellationToken = default)
    {
        var model = preset.ModelId is Guid id ? await _context.LocalModels.FindAsync([id], cancellationToken) : null;
        var engine = (preset.ServerInstance ?? await _context.ServerInstances.FindAsync([preset.ServerInstanceId], cancellationToken))?.Engine
            ?? ServerEngine.LlamaCpp;
        return PresetMemoryEstimator.Estimate(preset, model, _fileSize, engine);
    }

    /// <summary>Backwards-compatible device-budget estimate (VRAM only).</summary>
    public async Task<long> EstimateAsync(ModelPreset preset, CancellationToken cancellationToken = default)
        => (await EstimateBreakdownAsync(preset, cancellationToken)).DeviceBytes;

    private sealed class GateLock : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Gate.Release();
        }
    }

    private sealed class NoopLock : IDisposable
    {
        public static readonly NoopLock Instance = new();
        public void Dispose() { }
    }
}
