using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Guards the "latest stat per preset" lookup used by the dashboard's last-request throughput
/// block. The query relies on the <c>(PresetId, Timestamp)</c> index and the round-trip-UTC
/// timestamp converter, so these tests run it against real SQLite rather than an in-memory list.
/// </summary>
public class StatisticsServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly StatisticsService _service;

    public StatisticsServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _service = new StatisticsService(_context, new StubStatHubPublisher(), new StubApiKeyUsageService());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso);

    private async Task<(ServerInstance Server, ModelPreset Preset)> AddServerWithPresetAsync(string name)
    {
        var server = new ServerInstance { Name = name, Engine = ServerEngine.LlamaCpp };
        _context.ServerInstances.Add(server);

        var preset = new ModelPreset
        {
            ServerInstanceId = server.Id,
            Name = name + "-model",
            ModelPath = "model.gguf",
        };
        _context.ModelPresets.Add(preset);

        await _context.SaveChangesAsync();
        return (server, preset);
    }

    private async Task AddStatAsync(Guid serverId, Guid? presetId, DateTimeOffset timestamp, int promptTokens = 100, double generationMs = 1000)
    {
        _context.ModelStatistics.Add(new ModelStatistics
        {
            ServerInstanceId = serverId,
            PresetId = presetId,
            Timestamp = timestamp,
            PromptTokensProcessed = promptTokens,
            PromptProcessingMs = 100,
            GeneratedTokenCount = 10,
            GenerationMs = generationMs,
        });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task GetLatestByPresetAsync_ReturnsNewestRowPerPreset()
    {
        var (server, preset) = await AddServerWithPresetAsync("alpha");
        await AddStatAsync(server.Id, preset.Id, At("2026-12-01T10:00:00Z"), promptTokens: 50);
        await AddStatAsync(server.Id, preset.Id, At("2026-12-01T12:00:00Z"), promptTokens: 500);
        await AddStatAsync(server.Id, preset.Id, At("2026-12-01T11:00:00Z"), promptTokens: 100);

        var latest = await _service.GetLatestByPresetAsync(new[] { preset.Id });

        var row = Assert.Single(latest).Value;
        Assert.Equal(preset.Id, latest.Keys.Single());
        Assert.Equal(500, row.PromptTokensProcessed);
        Assert.Equal(At("2026-12-01T12:00:00Z"), row.Timestamp);
        // AsNoTracking: the returned entity is not attached to the context.
        Assert.Equal(EntityState.Detached, _context.Entry(row).State);
    }

    [Fact]
    public async Task GetLatestByPresetAsync_IgnoresAnotherPresetsNewerRow()
    {
        var (server, preset) = await AddServerWithPresetAsync("alpha");
        var (_, otherPreset) = await AddServerWithPresetAsync("beta");

        await AddStatAsync(server.Id, preset.Id, At("2026-12-01T10:00:00Z"), promptTokens: 100);
        // Newer, but for a different preset — must not leak into the requested preset's value.
        await AddStatAsync(server.Id, otherPreset.Id, At("2026-12-01T12:00:00Z"), promptTokens: 999);

        var latest = await _service.GetLatestByPresetAsync(new[] { preset.Id, otherPreset.Id });

        Assert.Equal(2, latest.Count);
        Assert.Equal(100, latest[preset.Id].PromptTokensProcessed);
        Assert.Equal(999, latest[otherPreset.Id].PromptTokensProcessed);
        Assert.Equal(At("2026-12-01T10:00:00Z"), latest[preset.Id].Timestamp);
    }

    [Fact]
    public async Task GetLatestByPresetAsync_EmptyInput_ReturnsEmpty()
    {
        var latest = await _service.GetLatestByPresetAsync(Array.Empty<Guid>());

        Assert.Empty(latest);
    }

    [Fact]
    public async Task GetLatestByPresetAsync_OmitsPresetsWithNoRows()
    {
        var (server, preset) = await AddServerWithPresetAsync("alpha");
        var (_, emptyPreset) = await AddServerWithPresetAsync("beta");
        await AddStatAsync(server.Id, preset.Id, At("2026-12-01T10:00:00Z"));

        var latest = await _service.GetLatestByPresetAsync(new[] { preset.Id, emptyPreset.Id });

        var row = Assert.Single(latest);
        Assert.Equal(preset.Id, row.Key);
        Assert.False(latest.ContainsKey(emptyPreset.Id));
    }

    private sealed class StubStatHubPublisher : IStatHubPublisher
    {
        public Task PublishAsync(ModelStatistics stat) => Task.CompletedTask;
    }

    private sealed class StubApiKeyUsageService : IApiKeyUsageService
    {
        public Task RecordAsync(Guid? apiKeyId, string modelName, Guid? presetId, long promptTokens, long generatedTokens, DateTimeOffset? at = null)
            => Task.CompletedTask;

        public Task<IReadOnlyList<ApiKeyUsageReportRow>> GetReportAsync(UsageReportQuery query)
            => Task.FromResult<IReadOnlyList<ApiKeyUsageReportRow>>(Array.Empty<ApiKeyUsageReportRow>());
    }
}
