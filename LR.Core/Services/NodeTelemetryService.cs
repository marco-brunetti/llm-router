using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Persists and queries periodic node telemetry samples for remote agents.
/// </summary>
public class NodeTelemetryService : INodeTelemetryService
{
    private readonly LRDbContext _context;

    public NodeTelemetryService(LRDbContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public async Task RecordAsync(Guid agentId, AgentSystemInfo info, DateTimeOffset timestamp, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        var gpus = info.Gpus ?? new List<AgentGpuInfo>();

        long? memoryUsed = null;
        if (info.TotalMemoryBytes is { } total && info.AvailableMemoryBytes is { } available)
            memoryUsed = total > available ? total - available : 0;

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

        var sample = new NodeTelemetrySample
        {
            AgentId = agentId,
            Timestamp = timestamp,
            CpuPercent = info.CpuPercent,
            CpuTemperatureC = info.CpuTemperatureC,
            MemoryTotalBytes = info.TotalMemoryBytes,
            MemoryUsedBytes = memoryUsed,
            GpuCount = gpus.Count,
            GpuName = gpuName,
            GpuUtilizationPercent = MaxOrNull(gpus.Select(g => g.UtilizationPercent is { } u ? (double?)u : null)),
            GpuTemperatureC = MaxOrNull(gpus.Select(g => g.TemperatureC)),
            GpuMemoryUsedBytes = SumOrNull(gpus.Select(g => g.MemoryUsedBytes)),
            GpuMemoryTotalBytes = SumOrNull(gpus.Select(g => g.MemoryTotalBytes)),
            GpusJson = JsonSerializer.Serialize(gpus, AgentProtocol.JsonOptions),
        };

        _context.NodeTelemetrySamples.Add(sample);
        await _context.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<NodeTelemetryPoint?> GetLatestAsync(Guid agentId, CancellationToken ct = default)
    {
        return await _context.NodeTelemetrySamples
            .AsNoTracking()
            .Where(s => s.AgentId == agentId)
            .OrderByDescending(s => s.Timestamp)
            .ThenByDescending(s => s.Id)
            .Select(s => new NodeTelemetryPoint
            {
                Timestamp = s.Timestamp,
                CpuPercent = s.CpuPercent,
                CpuTemperatureC = s.CpuTemperatureC,
                MemoryUsedBytes = s.MemoryUsedBytes,
                MemoryTotalBytes = s.MemoryTotalBytes,
                GpuCount = s.GpuCount,
                GpuName = s.GpuName,
                GpuUtilizationPercent = s.GpuUtilizationPercent,
                GpuTemperatureC = s.GpuTemperatureC,
                GpuMemoryUsedBytes = s.GpuMemoryUsedBytes,
                GpuMemoryTotalBytes = s.GpuMemoryTotalBytes,
            })
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NodeTelemetryPoint>> GetSeriesAsync(
        Guid agentId,
        DateTimeOffset from,
        DateTimeOffset to,
        int maxPoints = 360,
        CancellationToken ct = default)
    {
        if (from > to)
            (from, to) = (to, from);

        if (maxPoints < 1)
            maxPoints = 1;

        var samples = await _context.NodeTelemetrySamples
            .AsNoTracking()
            .Where(s => s.AgentId == agentId && s.Timestamp >= from && s.Timestamp <= to)
            .OrderBy(s => s.Timestamp)
            .ThenBy(s => s.Id)
            .ToListAsync(ct);

        if (samples.Count <= maxPoints)
            return samples.Select(ToPoint).ToList();

        return Bucket(samples, from, to, maxPoints);
    }

    /// <inheritdoc />
    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        // Timestamp is round-trip UTC text (see LRDbContext), so this is a single indexed DELETE.
        return await _context.NodeTelemetrySamples
            .Where(s => s.Timestamp < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    private static IReadOnlyList<NodeTelemetryPoint> Bucket(
        List<NodeTelemetrySample> samples,
        DateTimeOffset from,
        DateTimeOffset to,
        int maxPoints)
    {
        var span = to - from;
        var bucketSeconds = Math.Max(1, Math.Ceiling(span.TotalSeconds / maxPoints));
        var bucketTicks = TimeSpan.FromSeconds(bucketSeconds).Ticks;
        var bucketCount = span <= TimeSpan.Zero
            ? 1
            : (int)Math.Min(maxPoints, Math.Max(1, Math.Ceiling(span.Ticks / (double)bucketTicks)));

        var buckets = new List<BucketAccumulator>();
        int? currentIndex = null;
        foreach (var sample in samples)
        {
            var offsetTicks = Math.Max(0, (sample.Timestamp - from).Ticks);
            var index = (int)Math.Min(bucketCount - 1, offsetTicks / bucketTicks);
            if (currentIndex != index)
            {
                buckets.Add(new BucketAccumulator
                {
                    Start = from.AddTicks((long)index * bucketTicks),
                });
                currentIndex = index;
            }
            buckets[^1].Add(sample);
        }

        return buckets.Select(b => b.ToPoint()).ToList();
    }

    private static NodeTelemetryPoint ToPoint(NodeTelemetrySample s) => new()
    {
        Timestamp = s.Timestamp,
        CpuPercent = s.CpuPercent,
        CpuTemperatureC = s.CpuTemperatureC,
        MemoryUsedBytes = s.MemoryUsedBytes,
        MemoryTotalBytes = s.MemoryTotalBytes,
        GpuCount = s.GpuCount,
        GpuName = s.GpuName,
        GpuUtilizationPercent = s.GpuUtilizationPercent,
        GpuTemperatureC = s.GpuTemperatureC,
        GpuMemoryUsedBytes = s.GpuMemoryUsedBytes,
        GpuMemoryTotalBytes = s.GpuMemoryTotalBytes,
    };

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

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>Aggregates all samples falling into one equal-width time bucket.</summary>
    private sealed class BucketAccumulator
    {
        public DateTimeOffset Start { get; init; }

        private int _gpuCount;
        private string? _gpuName;

        private double _cpuPercentSum;
        private int _cpuPercentCount;
        private double _cpuTempSum;
        private int _cpuTempCount;
        private long _memoryUsedSum;
        private int _memoryUsedCount;
        private long _memoryTotalSum;
        private int _memoryTotalCount;
        private double _gpuUtilSum;
        private int _gpuUtilCount;
        private double _gpuTempSum;
        private int _gpuTempCount;
        private long _gpuMemUsedSum;
        private int _gpuMemUsedCount;
        private long _gpuMemTotalSum;
        private int _gpuMemTotalCount;

        public void Add(NodeTelemetrySample s)
        {
            if (s.CpuPercent is { } cpu) { _cpuPercentSum += cpu; _cpuPercentCount++; }
            if (s.CpuTemperatureC is { } cpuTemp) { _cpuTempSum += cpuTemp; _cpuTempCount++; }
            if (s.MemoryUsedBytes is { } memUsed) { _memoryUsedSum += memUsed; _memoryUsedCount++; }
            if (s.MemoryTotalBytes is { } memTotal) { _memoryTotalSum += memTotal; _memoryTotalCount++; }
            if (s.GpuUtilizationPercent is { } gpuUtil) { _gpuUtilSum += gpuUtil; _gpuUtilCount++; }
            if (s.GpuTemperatureC is { } gpuTemp) { _gpuTempSum += gpuTemp; _gpuTempCount++; }
            if (s.GpuMemoryUsedBytes is { } gpuMemUsed) { _gpuMemUsedSum += gpuMemUsed; _gpuMemUsedCount++; }
            if (s.GpuMemoryTotalBytes is { } gpuMemTotal) { _gpuMemTotalSum += gpuMemTotal; _gpuMemTotalCount++; }

            if (s.GpuCount > _gpuCount)
                _gpuCount = s.GpuCount;
            if (s.GpuName is not null)
                _gpuName = s.GpuName;
        }

        public NodeTelemetryPoint ToPoint() => new()
        {
            Timestamp = Start,
            CpuPercent = _cpuPercentCount > 0 ? _cpuPercentSum / _cpuPercentCount : null,
            CpuTemperatureC = _cpuTempCount > 0 ? _cpuTempSum / _cpuTempCount : null,
            MemoryUsedBytes = _memoryUsedCount > 0
                ? (long)Math.Round(_memoryUsedSum / (double)_memoryUsedCount, MidpointRounding.AwayFromZero)
                : null,
            MemoryTotalBytes = _memoryTotalCount > 0
                ? (long)Math.Round(_memoryTotalSum / (double)_memoryTotalCount, MidpointRounding.AwayFromZero)
                : null,
            GpuCount = _gpuCount,
            GpuName = _gpuName,
            GpuUtilizationPercent = _gpuUtilCount > 0 ? _gpuUtilSum / _gpuUtilCount : null,
            GpuTemperatureC = _gpuTempCount > 0 ? _gpuTempSum / _gpuTempCount : null,
            GpuMemoryUsedBytes = _gpuMemUsedCount > 0
                ? (long)Math.Round(_gpuMemUsedSum / (double)_gpuMemUsedCount, MidpointRounding.AwayFromZero)
                : null,
            GpuMemoryTotalBytes = _gpuMemTotalCount > 0
                ? (long)Math.Round(_gpuMemTotalSum / (double)_gpuMemTotalCount, MidpointRounding.AwayFromZero)
                : null,
        };
    }
}
