using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Exercises node telemetry recording, lookup, bucketing and retention against real SQLite so the
/// timestamp converter, indexes and cascade FK behave like production.
/// </summary>
public class NodeTelemetryServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly NodeTelemetryService _service;

    public NodeTelemetryServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using (var pragma = _connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _service = new NodeTelemetryService(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso);

    private async Task<RemoteAgent> AddAgentAsync(string name = "node")
    {
        var agent = new RemoteAgent { Name = name, SecretHash = "hash-" + name };
        _context.RemoteAgents.Add(agent);
        await _context.SaveChangesAsync();
        return agent;
    }

    [Fact]
    public async Task RecordAsync_MapsMemoryAndAggregatesGpus()
    {
        var agent = await AddAgentAsync();
        var timestamp = At("2026-12-01T10:00:00Z");
        var info = new AgentSystemInfo
        {
            CpuPercent = 42.5,
            CpuTemperatureC = 57.25,
            TotalMemoryBytes = 32L * 1024 * 1024 * 1024,
            AvailableMemoryBytes = 12L * 1024 * 1024 * 1024,
            Gpus = new List<AgentGpuInfo>
            {
                new()
                {
                    Name = "GPU One",
                    MemoryTotalBytes = 8L * 1024 * 1024 * 1024,
                    MemoryUsedBytes = 2L * 1024 * 1024 * 1024,
                    UtilizationPercent = 35,
                    TemperatureC = 61.5,
                },
                new()
                {
                    Name = "GPU Two",
                    MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
                    MemoryUsedBytes = 3L * 1024 * 1024 * 1024,
                    UtilizationPercent = 80,
                    TemperatureC = 72.0,
                },
            },
        };

        await _service.RecordAsync(agent.Id, info, timestamp);

        var sample = await _context.NodeTelemetrySamples.AsNoTracking().SingleAsync();
        Assert.Equal(agent.Id, sample.AgentId);
        Assert.Equal(timestamp, sample.Timestamp);
        Assert.Equal(42.5, sample.CpuPercent!.Value);
        Assert.Equal(57.25, sample.CpuTemperatureC!.Value);
        Assert.Equal(32L * 1024 * 1024 * 1024, sample.MemoryTotalBytes!.Value);
        Assert.Equal(20L * 1024 * 1024 * 1024, sample.MemoryUsedBytes!.Value);
        Assert.Equal(2, sample.GpuCount);
        Assert.Equal("GPU One, GPU Two", sample.GpuName);
        Assert.Equal(80.0, sample.GpuUtilizationPercent!.Value);
        Assert.Equal(72.0, sample.GpuTemperatureC!.Value);
        Assert.Equal(5L * 1024 * 1024 * 1024, sample.GpuMemoryUsedBytes!.Value);
        Assert.Equal(24L * 1024 * 1024 * 1024, sample.GpuMemoryTotalBytes!.Value);
        Assert.NotNull(sample.GpusJson);

        var gpus = JsonSerializer.Deserialize<List<AgentGpuInfo>>(sample.GpusJson!, AgentProtocol.JsonOptions);
        Assert.NotNull(gpus);
        Assert.Equal(2, gpus!.Count);
        Assert.Equal("GPU One", gpus[0].Name);
        Assert.Equal(61.5, gpus[0].TemperatureC!.Value);
        Assert.Equal(72.0, gpus[1].TemperatureC!.Value);
    }

    [Fact]
    public async Task RecordAsync_WithMissingData_LeavesAggregatesNullAndClampsMemory()
    {
        var agent = await AddAgentAsync();
        var timestamp = At("2026-12-01T10:00:00Z");

        await _service.RecordAsync(agent.Id, new AgentSystemInfo
        {
            Gpus = new List<AgentGpuInfo>
            {
                new() { Name = " ", Vendor = "NVIDIA" },
            },
        }, timestamp);

        await _service.RecordAsync(agent.Id, new AgentSystemInfo
        {
            TotalMemoryBytes = 100,
            AvailableMemoryBytes = 150,
            Gpus = new List<AgentGpuInfo>
            {
                new()
                {
                    Name = " NVIDIA RTX 4070 ",
                    UtilizationPercent = 25,
                    TemperatureC = 50.5,
                    MemoryUsedBytes = null,
                    MemoryTotalBytes = 8,
                },
                new()
                {
                    Name = "NVIDIA RTX 4070",
                    MemoryUsedBytes = 2,
                    MemoryTotalBytes = null,
                },
            },
        }, timestamp.AddSeconds(5));

        var samples = await _context.NodeTelemetrySamples.AsNoTracking().OrderBy(s => s.Timestamp).ToListAsync();
        Assert.Equal(2, samples.Count);

        var empty = samples[0];
        Assert.Null(empty.CpuPercent);
        Assert.Null(empty.CpuTemperatureC);
        Assert.Null(empty.MemoryTotalBytes);
        Assert.Null(empty.MemoryUsedBytes);
        Assert.Equal(1, empty.GpuCount);
        Assert.Null(empty.GpuName);
        Assert.Null(empty.GpuUtilizationPercent);
        Assert.Null(empty.GpuTemperatureC);
        Assert.Null(empty.GpuMemoryUsedBytes);
        Assert.Null(empty.GpuMemoryTotalBytes);
        Assert.NotNull(empty.GpusJson);
        var emptyGpus = JsonSerializer.Deserialize<List<AgentGpuInfo>>(empty.GpusJson!, AgentProtocol.JsonOptions);
        Assert.Single(emptyGpus!);

        var partial = samples[1];
        Assert.Equal(100L, partial.MemoryTotalBytes!.Value);
        Assert.Equal(0L, partial.MemoryUsedBytes!.Value);
        Assert.Equal(2, partial.GpuCount);
        Assert.Equal("NVIDIA RTX 4070", partial.GpuName);
        Assert.Equal(25.0, partial.GpuUtilizationPercent!.Value);
        Assert.Equal(50.5, partial.GpuTemperatureC!.Value);
        Assert.Equal(2L, partial.GpuMemoryUsedBytes!.Value);
        Assert.Equal(8L, partial.GpuMemoryTotalBytes!.Value);
    }

    [Fact]
    public async Task RecordAsync_JoinsDistinctGpuNamesAndTruncatesToColumnLength()
    {
        var agent = await AddAgentAsync();
        var longName = new string('G', 300);

        await _service.RecordAsync(agent.Id, new AgentSystemInfo
        {
            Gpus = new List<AgentGpuInfo>
            {
                new() { Name = longName },
                new() { Name = "Second" },
            },
        }, At("2026-12-01T10:00:00Z"));

        var sample = await _context.NodeTelemetrySamples.AsNoTracking().SingleAsync();
        Assert.Equal(256, sample.GpuName!.Length);
        Assert.Equal(longName[..256], sample.GpuName);
    }

    [Fact]
    public async Task GetLatestAsync_ReturnsNewestSampleForAgentOnly()
    {
        var agent = await AddAgentAsync("a");
        var other = await AddAgentAsync("b");
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 10 }, At("2026-12-01T10:00:00Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 30 }, At("2026-12-01T10:00:10Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 20 }, At("2026-12-01T10:00:05Z"));
        await _service.RecordAsync(other.Id, new AgentSystemInfo { CpuPercent = 99 }, At("2026-12-01T10:00:20Z"));

        var latest = await _service.GetLatestAsync(agent.Id);

        Assert.NotNull(latest);
        Assert.Equal(At("2026-12-01T10:00:10Z"), latest!.Timestamp);
        Assert.Equal(30.0, latest.CpuPercent!.Value);
        Assert.Null(await _service.GetLatestAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetSeriesAsync_ReturnsRawPointsInRangeOrdered()
    {
        var agent = await AddAgentAsync();
        var other = await AddAgentAsync("other");
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 30 }, At("2026-12-01T10:00:30Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 10 }, At("2026-12-01T10:00:10Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 20 }, At("2026-12-01T10:00:20Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 5 }, At("2026-12-01T10:00:00Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 40 }, At("2026-12-01T10:00:40Z"));
        await _service.RecordAsync(other.Id, new AgentSystemInfo { CpuPercent = 77 }, At("2026-12-01T10:00:20Z"));

        var series = await _service.GetSeriesAsync(agent.Id, At("2026-12-01T10:00:10Z"), At("2026-12-01T10:00:30Z"));

        Assert.Equal(3, series.Count);
        Assert.Equal(new[] { 10.0, 20.0, 30.0 }, series.Select(p => p.CpuPercent!.Value).ToArray());
        Assert.Equal(
            new[] { At("2026-12-01T10:00:10Z"), At("2026-12-01T10:00:20Z"), At("2026-12-01T10:00:30Z") },
            series.Select(p => p.Timestamp).ToArray());
    }

    [Fact]
    public async Task GetSeriesAsync_SwapsReversedRange()
    {
        var agent = await AddAgentAsync();
        await _service.RecordAsync(agent.Id, new AgentSystemInfo { CpuPercent = 10 }, At("2026-12-01T10:00:10Z"));

        var series = await _service.GetSeriesAsync(agent.Id, At("2026-12-01T10:00:30Z"), At("2026-12-01T10:00:00Z"));

        var point = Assert.Single(series);
        Assert.Equal(10.0, point.CpuPercent!.Value);
        Assert.Equal(At("2026-12-01T10:00:10Z"), point.Timestamp);
    }

    [Fact]
    public async Task GetSeriesAsync_BucketsAndAveragesWhenAboveMaxPoints()
    {
        var agent = await AddAgentAsync();
        var from = At("2026-12-01T10:00:00Z");
        var to = from.AddSeconds(10);

        // 7 samples over 10 s with maxPoints=5 => 2 s buckets at 0, 2, 4, 6, 8 s.
        await RecordRawAsync(agent.Id, from.AddMilliseconds(500), new NodeTelemetrySample
        {
            CpuPercent = 10,
            CpuTemperatureC = 40,
            MemoryUsedBytes = 100,
            MemoryTotalBytes = 1000,
            GpuCount = 1,
            GpuName = "GPU A",
            GpuUtilizationPercent = 20,
            GpuTemperatureC = 30,
            GpuMemoryUsedBytes = 10,
            GpuMemoryTotalBytes = 100,
        });
        await RecordRawAsync(agent.Id, from.AddSeconds(1), new NodeTelemetrySample
        {
            CpuPercent = null,
            CpuTemperatureC = 50,
            MemoryUsedBytes = 200,
            MemoryTotalBytes = null,
            GpuCount = 2,
            GpuName = "GPU A",
            GpuUtilizationPercent = null,
            GpuTemperatureC = null,
            GpuMemoryUsedBytes = 20,
            GpuMemoryTotalBytes = null,
        });
        await RecordRawAsync(agent.Id, from.AddMilliseconds(2500), new NodeTelemetrySample
        {
            CpuPercent = 20,
            GpuCount = 1,
            GpuName = "GPU B",
        });
        await RecordRawAsync(agent.Id, from.AddMilliseconds(4500), new NodeTelemetrySample
        {
            CpuPercent = 30,
            GpuCount = 0,
            GpuName = null,
        });
        await RecordRawAsync(agent.Id, from.AddMilliseconds(6500), new NodeTelemetrySample
        {
            CpuPercent = 40,
            GpuCount = 1,
            GpuName = "GPU C",
        });
        await RecordRawAsync(agent.Id, from.AddMilliseconds(8500), new NodeTelemetrySample
        {
            CpuPercent = 50,
            CpuTemperatureC = 60,
            GpuCount = 2,
            GpuName = "GPU D",
            GpuTemperatureC = 70,
        });
        // Right at the end of the range: must fold into the last bucket, not create a sixth.
        await RecordRawAsync(agent.Id, to, new NodeTelemetrySample
        {
            CpuPercent = 70,
            CpuTemperatureC = 80,
            GpuCount = 1,
            GpuName = "GPU E",
            GpuTemperatureC = 70,
        });

        var series = await _service.GetSeriesAsync(agent.Id, from, to, maxPoints: 5);

        Assert.Equal(5, series.Count);
        Assert.Equal(
            Enumerable.Range(0, 5).Select(i => from.AddSeconds(i * 2)).ToArray(),
            series.Select(p => p.Timestamp).ToArray());

        var b0 = series[0];
        Assert.Equal(10.0, b0.CpuPercent!.Value, 6);
        Assert.Equal(45.0, b0.CpuTemperatureC!.Value, 6);
        Assert.Equal(150L, b0.MemoryUsedBytes!.Value);
        Assert.Equal(1000L, b0.MemoryTotalBytes!.Value);
        Assert.Equal(2, b0.GpuCount);
        Assert.Equal("GPU A", b0.GpuName);
        Assert.Equal(20.0, b0.GpuUtilizationPercent!.Value, 6);
        Assert.Equal(30.0, b0.GpuTemperatureC!.Value, 6);
        Assert.Equal(15L, b0.GpuMemoryUsedBytes!.Value);
        Assert.Equal(100L, b0.GpuMemoryTotalBytes!.Value);

        var b1 = series[1];
        Assert.Equal(20.0, b1.CpuPercent!.Value, 6);
        Assert.Null(b1.CpuTemperatureC);
        Assert.Null(b1.MemoryUsedBytes);
        Assert.Equal(1, b1.GpuCount);
        Assert.Equal("GPU B", b1.GpuName);

        Assert.Equal(30.0, series[2].CpuPercent!.Value, 6);
        Assert.Null(series[2].GpuName);

        Assert.Equal(40.0, series[3].CpuPercent!.Value, 6);
        Assert.Equal("GPU C", series[3].GpuName);

        var b4 = series[4];
        Assert.Equal(60.0, b4.CpuPercent!.Value, 6);
        Assert.Equal(70.0, b4.CpuTemperatureC!.Value, 6);
        Assert.Equal(2, b4.GpuCount);
        Assert.Equal("GPU E", b4.GpuName);
        Assert.Equal(70.0, b4.GpuTemperatureC!.Value, 6);
    }

    [Fact]
    public async Task DeleteOlderThanAsync_DeletesStrictlyOlderRows()
    {
        var agent = await AddAgentAsync();
        await _service.RecordAsync(agent.Id, new AgentSystemInfo(), At("2026-12-01T09:00:00Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo(), At("2026-12-01T10:00:00Z"));
        await _service.RecordAsync(agent.Id, new AgentSystemInfo(), At("2026-12-01T11:00:00Z"));
        _context.ChangeTracker.Clear();

        var deleted = await _service.DeleteOlderThanAsync(At("2026-12-01T10:00:00Z"));

        Assert.Equal(1, deleted);
        var remaining = await _context.NodeTelemetrySamples.AsNoTracking().OrderBy(s => s.Timestamp).ToListAsync();
        Assert.Equal(
            new[] { At("2026-12-01T10:00:00Z"), At("2026-12-01T11:00:00Z") },
            remaining.Select(s => s.Timestamp).ToArray());
        Assert.Equal(0, await _service.DeleteOlderThanAsync(At("2026-12-01T10:00:00Z")));
    }

    [Fact]
    public async Task DeletingAgent_CascadesTelemetrySamples()
    {
        var doomed = await AddAgentAsync("doomed");
        var keep = await AddAgentAsync("keep");
        await _service.RecordAsync(doomed.Id, new AgentSystemInfo { CpuPercent = 10 }, At("2026-12-01T10:00:00Z"));
        await _service.RecordAsync(keep.Id, new AgentSystemInfo { CpuPercent = 20 }, At("2026-12-01T10:00:00Z"));
        _context.ChangeTracker.Clear();

        var loaded = await _context.RemoteAgents.FindAsync(doomed.Id);
        Assert.NotNull(loaded);
        _context.RemoteAgents.Remove(loaded!);
        await _context.SaveChangesAsync();

        var remaining = await _context.NodeTelemetrySamples.AsNoTracking().ToListAsync();
        var sample = Assert.Single(remaining);
        Assert.Equal(keep.Id, sample.AgentId);
    }

    [Fact]
    public async Task RecordAsync_WithUnknownAgent_ViolatesForeignKey()
    {
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            _service.RecordAsync(Guid.NewGuid(), new AgentSystemInfo(), At("2026-12-01T10:00:00Z")));
    }

    private async Task RecordRawAsync(Guid agentId, DateTimeOffset timestamp, NodeTelemetrySample sample)
    {
        sample.AgentId = agentId;
        sample.Timestamp = timestamp;
        _context.NodeTelemetrySamples.Add(sample);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }
}
