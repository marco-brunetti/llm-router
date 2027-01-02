using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class ServerManagerMemoryAdmissionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly GatewaySettings _settings;

    public ServerManagerMemoryAdmissionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _settings = new GatewaySettings { MemoryGuardMode = MemoryGuardMode.Enforce };
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private async Task<(ServerInstance Server, ModelPreset Preset)> AddServerAsync(int budgetMb, int presetDeviceMb)
    {
        _context.MemoryGroups.Add(new MemoryGroup { Name = "gpu0", BudgetMb = budgetMb });
        var server = new ServerInstance { Name = "GPU-1", Status = ServerStatus.Idle, MemoryGroup = "gpu0" };
        _context.ServerInstances.Add(server);
        await _context.SaveChangesAsync();
        var preset = new ModelPreset
        {
            Name = "big-model",
            ServerInstanceId = server.Id,
            ModelPath = "/m.gguf",
            DeviceMemoryEstimateMb = presetDeviceMb,
        };
        _context.ModelPresets.Add(preset);
        await _context.SaveChangesAsync();
        server.ActivePresetId = preset.Id;
        await _context.SaveChangesAsync();
        return (server, preset);
    }

    private ServerManager CreateManager(RouterMetrics metrics) => new(
        _context,
        new StubProviderFactory(),
        new ProviderRegistry(),
        new ThrowingScopeFactory(),
        new NullProgressPublisher(),
        new ServerConcurrencyLimiter(),
        new ServerLifecycleGate(),
        new RequestQueueService(_settings, metrics),
        _settings,
        metrics);

    [Fact]
    public async Task StartAsync_InEnforceMode_RefusesOverBudgetStart_AndRecordsMetric()
    {
        var (server, preset) = await AddServerAsync(budgetMb: 1000, presetDeviceMb: 5000);
        var metrics = new RouterMetrics();
        var manager = CreateManager(metrics);

        var ex = await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => manager.StartAsync(server.Id));
        Assert.Contains("device VRAM", ex.Message);
        Assert.Contains("MemoryGuardMode=Enforce", ex.Message);

        _context.ChangeTracker.Clear();
        var reloaded = await _context.ServerInstances.AsNoTracking().SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, reloaded.Status);

        var text = metrics.Render();
        Assert.Contains(
            $"lr_memory_admission_rejected_total{{server=\"GPU-1\",preset=\"{preset.Name}\",reason=\"device\"}} 1",
            text);
    }

    [Fact]
    public async Task TryAutoStart_InEnforceMode_RethrowsMemoryRejection()
    {
        var (server, _) = await AddServerAsync(budgetMb: 1000, presetDeviceMb: 5000);
        var metrics = new RouterMetrics();
        var manager = CreateManager(metrics);

        await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => manager.TryAutoStartAsync(server.Id));
    }

    [Fact]
    public async Task StartAsync_StrictOffload_RefusesOverBudgetStart_EvenInWarnMode()
    {
        _settings.MemoryGuardMode = MemoryGuardMode.Warn;
        var (server, preset) = await AddServerAsync(budgetMb: 1000, presetDeviceMb: 5000);
        preset.AdmissionClass = ModelAdmissionClass.StrictOffload;
        await _context.SaveChangesAsync();
        var metrics = new RouterMetrics();
        var manager = CreateManager(metrics);

        var ex = await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => manager.StartAsync(server.Id));
        Assert.Contains("device VRAM", ex.Message);
        Assert.Contains("StrictOffload", ex.Message);

        _context.ChangeTracker.Clear();
        var reloaded = await _context.ServerInstances.AsNoTracking().SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, reloaded.Status);
    }
}

internal sealed class StubProviderFactory : IBackendProviderFactory
{
    public IBackendProvider? Create(ServerEngine engine) => new StubProvider();

    private sealed class StubProvider : IBackendProvider
    {
        public ServerEngine Engine => ServerEngine.LlamaCpp;
        public Task<bool> StartProcessAsync(ModelPreset preset, int? port = null, Func<StartupProgressEvent, Task>? onProgress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<bool> RestartProcessAsync(ModelPreset preset, int? port = null, Func<StartupProgressEvent, Task>? onProgress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task StopProcessAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<RouteResponse?> SendRequestAsync(string payload, ApiProtocol protocol = ApiProtocol.OpenAI, CancellationToken cancellationToken = default)
            => Task.FromResult<RouteResponse?>(null);
        public Task<RouteResponse?> SendRawRequestAsync(string endpoint, string payload, CancellationToken cancellationToken = default)
            => Task.FromResult<RouteResponse?>(null);
        public IAsyncEnumerable<RouteStreamChunk> SendStreamRequestAsync(string payload, ApiProtocol protocol = ApiProtocol.OpenAI, CancellationToken cancellationToken = default)
            => EmptyStream();
        public void Configure(BackendConfigData configData) { }
        public void SetServerInstance(ServerInstance? instance) { }
        public string? GetStartCommand(ModelPreset preset, int? port = null) => null;

        private static async IAsyncEnumerable<RouteStreamChunk> EmptyStream()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

internal sealed class ThrowingScopeFactory : IServiceScopeFactory
{
    public IServiceScope CreateScope() => throw new InvalidOperationException("No DI scope in this unit test.");
}

internal sealed class NullProgressPublisher : ISignalRProgressPublisher
{
    public Task PublishAsync(StartupProgressEvent progressEvent) => Task.CompletedTask;
}
