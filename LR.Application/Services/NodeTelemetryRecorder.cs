using Microsoft.AspNetCore.SignalR;

using LR.Application.Hubs;
using LR.Core.Agents;
using LR.Core.Interfaces;

namespace LR.Application.Services;

/// <summary>
/// Persists an agent's periodic status sample through <see cref="INodeTelemetryService"/> and
/// broadcasts the latest live snapshot to dashboard clients over <see cref="StatsHub"/>.
/// </summary>
public sealed class NodeTelemetryRecorder
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<StatsHub> _hub;
    private readonly ILogger<NodeTelemetryRecorder> _logger;

    public NodeTelemetryRecorder(
        IServiceScopeFactory scopeFactory,
        IHubContext<StatsHub> hub,
        ILogger<NodeTelemetryRecorder> logger)
    {
        _scopeFactory = scopeFactory;
        _hub = hub;
        _logger = logger;
    }

    public async Task RecordAsync(Guid agentId, AgentSystemInfo info, string? agentName = null, CancellationToken ct = default)
    {
        var timestamp = DateTimeOffset.UtcNow;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var telemetry = scope.ServiceProvider.GetRequiredService<INodeTelemetryService>();
            await telemetry.RecordAsync(agentId, info, timestamp, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Telemetry is best-effort; a write failure must not interrupt agent status handling.
            _logger.LogWarning(ex, "Couldn't persist node telemetry for agent {AgentId}.", agentId);
        }

        var gpus = info.Gpus ?? [];
        long? memoryUsedBytes = info.TotalMemoryBytes is { } total && info.AvailableMemoryBytes is { } available
            ? total > available ? total - available : 0
            : null;

        var names = gpus
            .Select(g => g.Name?.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        string? gpuName = null;
        if (names.Count == 1)
        {
            gpuName = Truncate(names[0], 256);
        }
        else if (names.Count > 1)
        {
            var joined = string.Join(", ", names);
            gpuName = joined.Length <= 256 ? joined : Truncate(names[0], 256);
        }

        var latest = new
        {
            timestamp = timestamp.ToString("O"),
            cpuPercent = info.CpuPercent,
            cpuTemperatureC = info.CpuTemperatureC,
            memoryUsedBytes,
            memoryTotalBytes = info.TotalMemoryBytes,
            gpuCount = gpus.Count,
            gpuName,
            gpuUtilizationPercent = MaxOrNull(gpus.Select(g => g.UtilizationPercent is { } u ? (double?)u : null)),
            gpuTemperatureC = MaxOrNull(gpus.Select(g => g.TemperatureC)),
            gpuMemoryUsedBytes = SumOrNull(gpus.Select(g => g.MemoryUsedBytes)),
            gpuMemoryTotalBytes = SumOrNull(gpus.Select(g => g.MemoryTotalBytes)),
            gpuMemoryFreeBytes = SumOrNull(gpus.Select(g => g.MemoryFreeBytes)),
            gpuPowerWatts = SumOrNull(gpus.Select(g => g.PowerDrawWatts)),
            gpuPowerLimitWatts = SumOrNull(gpus.Select(g => g.PowerLimitWatts)),
            gpuSmClockMhz = MaxOrNull(gpus.Select(g => g.SmClockMhz)),
            gpuMemClockMhz = MaxOrNull(gpus.Select(g => g.MemClockMhz)),
            gpuPstate = gpus.Select(g => g.PState).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
            gpuThrottleReasons = gpus.SelectMany(g => g.ThrottleReasons ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToArray(),
            cpuPackageWatts = info.CpuPackageWatts,
        };

        var payload = new
        {
            agentId,
            name = agentName,
            online = true,
            lastSeenAt = timestamp.ToString("O"),
            latest,
        };

        try
        {
            await _hub.Clients.All.SendAsync("ReceiveNodeTelemetry", payload, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't broadcast node telemetry for agent {AgentId}.", agentId);
        }
    }

    private static double? MaxOrNull(IEnumerable<double?> values)
    {
        double? max = null;
        foreach (var value in values)
        {
            if (value is not { } v || !double.IsFinite(v)) continue;
            if (max is null || v > max.Value) max = v;
        }
        return max;
    }

    private static long? SumOrNull(IEnumerable<long?> values)
    {
        long sum = 0;
        var any = false;
        foreach (var value in values)
        {
            if (value is not { } v) continue;
            sum += v;
            any = true;
        }
        return any ? sum : null;
    }

    private static double? SumOrNull(IEnumerable<double?> values)
    {
        double sum = 0;
        var any = false;
        foreach (var value in values)
        {
            if (value is not { } v || !double.IsFinite(v)) continue;
            sum += v;
            any = true;
        }
        return any ? sum : null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
