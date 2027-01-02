using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class PresetMemoryEstimatorTests
{
    private const long Mb = 1024 * 1024;
    private const long Overhead = 512 * Mb;
    private const long HostProcessOverhead = 256 * Mb;
    private const long DefaultCacheRam = 8192 * Mb;

    private static long? Sizes(string path) => path switch
    {
        "/m.gguf" => 1000 * Mb,
        "/big-00001-of-00002.gguf" => 600 * Mb,
        "/big-00002-of-00002.gguf" => 400 * Mb,
        "/draft.gguf" => 100 * Mb,
        "/mmproj.gguf" => 50 * Mb,
        _ => null,
    };

    [Fact]
    public void LegacyTotalOverride_IsTotalFloor_NotDeviceOnly()
    {
        // No file on disk: derived device is just the 512 MB compute buffer; vLLM host overhead
        // is 256 MB, so a legacy 1234 MB total floors host at 1234 - 512 = 722 MB.
        var preset = new ModelPreset { ModelPath = "/missing.gguf", MemoryEstimateMb = 1234 };
        var estimate = PresetMemoryEstimator.Estimate(preset, null, Sizes, ServerEngine.Vllm);

        Assert.Equal(512 * Mb, estimate.DeviceBytes);
        Assert.Equal(1234 * Mb - 512 * Mb, estimate.HostBytes);
        Assert.Equal(1234 * Mb, estimate.TotalBytes);
        Assert.True(estimate.LegacyTotalOverride);
    }

    [Fact]
    public void ExplicitDeviceAndHostOverrides_Win()
    {
        var preset = new ModelPreset
        {
            ModelPath = "/m.gguf",
            DeviceMemoryEstimateMb = 4321,
            HostMemoryEstimateMb = 8765,
            MemoryEstimateMb = 99999,
        };
        var estimate = PresetMemoryEstimator.Estimate(preset, null, Sizes);

        Assert.Equal(4321 * Mb, estimate.DeviceBytes);
        Assert.Equal(8765 * Mb, estimate.HostBytes);
        Assert.True(estimate.ExplicitDeviceOverride);
        Assert.True(estimate.ExplicitHostOverride);
        Assert.False(estimate.LegacyTotalOverride);
    }

    [Fact]
    public void Weights_DeviceAndHost_AreSeparated()
    {
        var preset = new ModelPreset { ModelPath = "/m.gguf" };
        var estimate = PresetMemoryEstimator.Estimate(preset, null, Sizes);

        Assert.Equal(1000 * Mb + 50 * Mb + Overhead, estimate.DeviceBytes);
        Assert.Equal(DefaultCacheRam + HostProcessOverhead, estimate.HostBytes);
    }

    [Fact]
    public void SplitShards_DraftAndProjector_AreSummed()
    {
        var preset = new ModelPreset
        {
            ModelPath = "/big-00001-of-00002.gguf",
            SpecDraftModel = "/draft.gguf",
            Mmproj = "/mmproj.gguf",
        };
        var estimate = PresetMemoryEstimator.Estimate(preset, null, Sizes);

        // Main model (1000) + draft (100) on device; projector stays on host unless offloaded.
        long deviceWeights = 1100 * Mb;
        Assert.Equal(deviceWeights + (long)(deviceWeights * 0.05) + Overhead, estimate.DeviceBytes);
        long hostWeights = 50 * Mb;
        Assert.Equal(hostWeights + (long)(hostWeights * 0.05) + DefaultCacheRam + HostProcessOverhead, estimate.HostBytes);

        preset.MmprojOffload = true;
        var offloaded = PresetMemoryEstimator.Estimate(preset, null, Sizes);
        Assert.True(offloaded.DeviceBytes > estimate.DeviceBytes);
        Assert.True(offloaded.HostBytes < estimate.HostBytes);
    }

    [Fact]
    public void PartialOffload_ScalesWeights_AndPutsCpuShareInHost()
    {
        var preset = new ModelPreset { ModelPath = "/m.gguf", GpuLayers = 10, KvOffload = false };
        var model = new LocalModel { BlockCount = 40 };
        var estimate = PresetMemoryEstimator.Estimate(preset, model, Sizes);

        long deviceWeights = 250 * Mb;
        long hostWeights = 750 * Mb;
        Assert.Equal(deviceWeights + (long)(deviceWeights * 0.05) + Overhead, estimate.DeviceBytes);
        Assert.Equal(hostWeights + (long)(hostWeights * 0.05) + DefaultCacheRam + HostProcessOverhead, estimate.HostBytes);
    }

    [Fact]
    public void KvCache_FromMetadata_CountsTowardDeviceOrHostByOffload()
    {
        // 32 layers × 8 KV heads × 128 head dim × (2 + 2 bytes) × 4096 ctx = 512 MB
        var preset = new ModelPreset { ModelPath = "/missing.gguf", ContextSize = 4096 };
        var model = new LocalModel { BlockCount = 32, HeadCount = 32, KvHeadCount = 8, EmbeddingLength = 4096 };
        var estimate = PresetMemoryEstimator.Estimate(preset, model, Sizes);
        Assert.Equal(512 * Mb + Overhead, estimate.DeviceBytes);

        preset.CacheTypeK = preset.CacheTypeV = "q8_0";
        long q8Kv = (long)(512 * Mb * (34.0 / 32) / 2);
        var q8 = PresetMemoryEstimator.Estimate(preset, model, Sizes);
        Assert.Equal(q8Kv + Overhead, q8.DeviceBytes);

        // With KV offload disabled the cache moves to the host estimate.
        preset.CacheTypeK = preset.CacheTypeV = null;
        preset.KvOffload = false;
        var hostKv = PresetMemoryEstimator.Estimate(preset, model, Sizes);
        Assert.Equal(Overhead, hostKv.DeviceBytes);
        Assert.Equal(DefaultCacheRam + 512 * Mb + HostProcessOverhead, hostKv.HostBytes);
    }

    [Fact]
    public void CacheRam_OverrideAndDisable()
    {
        var preset = new ModelPreset { ModelPath = "/m.gguf", CacheRam = 0 };
        var noCache = PresetMemoryEstimator.Estimate(preset, null, Sizes);
        Assert.Equal(HostProcessOverhead, noCache.HostBytes);

        preset.CacheRam = 1024;
        var oneGb = PresetMemoryEstimator.Estimate(preset, null, Sizes);
        Assert.Equal(1024 * Mb + HostProcessOverhead, oneGb.HostBytes);
    }

    [Fact]
    public void CpuMoe_ShiftsWeightsToHost()
    {
        var model = new LocalModel { BlockCount = 40 };
        var onGpu = new ModelPreset { ModelPath = "/m.gguf" };
        var cpuMoe = new ModelPreset { ModelPath = "/m.gguf", CpuMoe = true };
        var gpuEstimate = PresetMemoryEstimator.Estimate(onGpu, model, Sizes);
        var cpuEstimate = PresetMemoryEstimator.Estimate(cpuMoe, model, Sizes);

        Assert.True(cpuEstimate.DeviceBytes < gpuEstimate.DeviceBytes);
        Assert.True(cpuEstimate.HostBytes > gpuEstimate.HostBytes);
    }
}

public class MemoryGroupSchedulerTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly ServerConcurrencyLimiter _limiter = new();
    private readonly List<Guid> _stopped = [];

    public MemoryGroupSchedulerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.MemoryGroups.Add(new MemoryGroup { Name = "gpu0", BudgetMb = 10_000 });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private (ServerInstance Server, ModelPreset Preset) Loaded(
        string name, int mb, ServerStatus status = ServerStatus.Running, string? group = "gpu0",
        Guid? agentId = null, int? hostMb = null)
    {
        var server = new ServerInstance { Name = name, Status = status, MemoryGroup = group, AgentId = agentId };
        _context.ServerInstances.Add(server);
        _context.SaveChanges();
        var preset = new ModelPreset
        {
            Name = name,
            ServerInstanceId = server.Id,
            ModelPath = "/x.gguf",
            DeviceMemoryEstimateMb = mb,
            HostMemoryEstimateMb = hostMb,
        };
        _context.ModelPresets.Add(preset);
        _context.SaveChanges();
        server.ActivePresetId = preset.Id;
        _context.SaveChanges();
        return (server, preset);
    }

    private Task<MemoryGroupScheduler.Result> MakeRoom(ServerInstance starting, ModelPreset preset, GatewaySettings? settings = null) =>
        new MemoryGroupScheduler(_context, _limiter, _ => null, settings).MakeRoomAsync(starting, preset, (id, _) =>
        {
            _stopped.Add(id);
            _context.ServerInstances.Find(id)!.Status = ServerStatus.Idle;
            return Task.CompletedTask;
        }, CancellationToken.None);

    private async Task<RemoteAgent> AddAgentAsync(Guid? id = null)
    {
        var agent = new RemoteAgent { Id = id ?? Guid.NewGuid(), Name = "node-" + Guid.NewGuid().ToString("N")[..6], SecretHash = "hash" };
        _context.RemoteAgents.Add(agent);
        await _context.SaveChangesAsync();
        return agent;
    }

    private async Task AddMeasurementAsync(ServerInstance server, ModelPreset preset, long? vramMb = null, long? rssMb = null, DateTimeOffset? at = null)
    {
        _context.ServerMemoryStats.Add(new ServerMemoryStats
        {
            ServerInstanceId = server.Id,
            AgentId = server.AgentId,
            PresetId = preset.Id,
            MeasuredVramBytes = vramMb is { } v ? v * Mb : null,
            PeakVramBytes = vramMb is { } pv ? pv * Mb : null,
            MeasuredRssBytes = rssMb is { } r ? r * Mb : null,
            PeakRssBytes = rssMb is { } pr ? pr * Mb : null,
            GpuProcessCount = 1,
            Source = "agent",
            MeasuredAt = at ?? DateTimeOffset.UtcNow,
        });
        await _context.SaveChangesAsync();
    }

    private async Task AddTelemetryAsync(Guid agentId, long totalMb, long usedMb, DateTimeOffset? at = null)
    {
        _context.NodeTelemetrySamples.Add(new NodeTelemetrySample
        {
            AgentId = agentId,
            Timestamp = at ?? DateTimeOffset.UtcNow,
            MemoryTotalBytes = totalMb * Mb,
            MemoryUsedBytes = usedMb * Mb,
        });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task Fits_NothingEvicted()
    {
        Loaded("a", 4000);
        var (target, preset) = Loaded("t", 5000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.True(result.Fits);
        Assert.Equal(9488 * Mb, result.DeviceBudgetBytes); // 10000 - 512 reserve
    }

    [Fact]
    public async Task EvictsLeastRecentlyUsedFirst_OnlyAsMuchAsNeeded()
    {
        var (older, _) = Loaded("older", 4000);
        var (newer, _) = Loaded("newer", 4000);
        _limiter.Touch(older.Id);
        await Task.Delay(5);
        _limiter.Touch(newer.Id);
        var (target, preset) = Loaded("t", 5000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset);

        Assert.Equal([older.Id], _stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task BusyAndStartingServers_AreNeverEvicted()
    {
        var (busy, _) = Loaded("busy", 6000);
        Loaded("starting", 3000, ServerStatus.Starting);
        using var lease = _limiter.TryAcquire(busy.Id, 1);
        var (target, preset) = Loaded("t", 5000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.False(result.Fits);
        Assert.False(result.DeviceFits);
    }

    [Fact]
    public async Task KeepLoadedPreset_IsNeverEvicted()
    {
        var (pinned, pinnedPreset) = Loaded("pinned", 4000);
        pinnedPreset.KeepLoaded = true;
        var (other, _) = Loaded("other", 4000);
        _limiter.Touch(other.Id); // more recent than "pinned", but "pinned" can't go
        _context.SaveChanges();
        var (target, preset) = Loaded("t", 5000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset);

        Assert.Equal([other.Id], _stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task OtherGroupsAndOwnServer_AreIgnored()
    {
        Loaded("other-gpu", 9000, group: "gpu1");
        var (target, preset) = Loaded("t", 9000);   // running: a model swap on itself

        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task NoGroup_IsUnmanaged()
    {
        Loaded("a", 9000);
        var (target, preset) = Loaded("t", 9000, ServerStatus.Idle, group: null);

        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.False(result.Managed);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task MeasuredVram_IsUsedInsteadOfEstimate_AndFreshMeasurementCanForceEviction()
    {
        var (loaded, loadedPreset) = Loaded("loaded", 1000);
        await AddMeasurementAsync(loaded, loadedPreset, vramMb: 9000, rssMb: 500);
        var (target, preset) = Loaded("t", 3000, ServerStatus.Idle);

        // 9000 measured + 3000 needed > 9488 effective budget, although the low estimate (1000)
        // would have fit without eviction.
        using var result = await MakeRoom(target, preset);

        Assert.Equal([loaded.Id], _stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task StaleMeasurement_IsIgnored_FallsBackToEstimate()
    {
        var (loaded, loadedPreset) = Loaded("loaded", 1000);
        await AddMeasurementAsync(loaded, loadedPreset, vramMb: 9000, rssMb: 500, at: DateTimeOffset.UtcNow.AddMinutes(-10));
        var (target, preset) = Loaded("t", 3000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task MeasurementForDifferentPreset_IsIgnored()
    {
        var (loaded, loadedPreset) = Loaded("loaded", 1000);
        await AddMeasurementAsync(loaded, loadedPreset, vramMb: 9000, rssMb: 500);
        // Swap the active preset without updating the measurement row.
        var (_, otherPreset) = Loaded("other", 1000);
        _context.ModelPresets.Add(new ModelPreset { Name = "other-on-loaded", ServerInstanceId = loaded.Id, ModelPath = "/y.gguf", DeviceMemoryEstimateMb = 1000 });
        await _context.SaveChangesAsync();
        loaded.ActivePresetId = _context.ModelPresets.Single(p => p.Name == "other-on-loaded").Id;
        await _context.SaveChangesAsync();

        var (target, preset) = Loaded("t", 3000, ServerStatus.Idle);
        using var result = await MakeRoom(target, preset);

        Assert.Empty(_stopped);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task HostBudget_UsesNodeTelemetry_AndEvictsIdleServerWhenNeeded()
    {
        var agent = await AddAgentAsync();
        var (loaded, loadedPreset) = Loaded("loaded", 1000, agentId: agent.Id, hostMb: 6000);
        var (target, targetPreset) = Loaded("target", 1000, ServerStatus.Idle, agentId: agent.Id, hostMb: 3000);
        // 16 GiB total - 4 GiB reserve = 12 GiB host budget; 13 GiB used now (6 GiB known loaded
        // server + 7 GiB other). Projected 7 + 6 + 3 = 16 GiB -> needs the idle server evicted.
        await AddTelemetryAsync(agent.Id, totalMb: 16 * 1024, usedMb: 13 * 1024);

        using var result = await MakeRoom(target, targetPreset);

        Assert.Equal([loaded.Id], _stopped);
        Assert.True(result.HostMeasured);
        Assert.True(result.HostFits);
        Assert.True(result.Fits);
        Assert.Equal(12 * 1024 * Mb, result.HostBudgetBytes);
    }

    [Fact]
    public async Task HostBudget_RefusesFitWhenNoEvictableServer()
    {
        var agent = await AddAgentAsync();
        var (busy, _) = Loaded("busy", 1000, agentId: agent.Id, hostMb: 6000);
        _ = _limiter.TryAcquire(busy.Id, 1); // pinned by an in-flight request
        var (target, targetPreset) = Loaded("target", 1000, ServerStatus.Idle, agentId: agent.Id, hostMb: 3000);
        await AddTelemetryAsync(agent.Id, totalMb: 16 * 1024, usedMb: 13 * 1024);

        using var result = await MakeRoom(target, targetPreset);

        Assert.Empty(_stopped);
        Assert.True(result.HostMeasured);
        Assert.False(result.HostFits);
        Assert.False(result.Fits);
    }

    [Fact]
    public async Task HostBudget_StaleTelemetryFallsBackToEstimatesOnly()
    {
        var agent = await AddAgentAsync();
        var (loaded, _) = Loaded("loaded", 1000, agentId: agent.Id, hostMb: 6000);
        var (target, targetPreset) = Loaded("target", 1000, ServerStatus.Idle, agentId: agent.Id, hostMb: 3000);
        await AddTelemetryAsync(agent.Id, totalMb: 16 * 1024, usedMb: 13 * 1024, at: DateTimeOffset.UtcNow.AddMinutes(-5));

        using var result = await MakeRoom(target, targetPreset);

        Assert.Empty(_stopped);
        Assert.False(result.HostMeasured);
        Assert.True(result.HostFits);
        Assert.True(result.Fits);
    }

    [Fact]
    public async Task EnforceMode_ReportsNotFitting_ForDeviceBudget()
    {
        var settings = new GatewaySettings { MemoryGuardMode = MemoryGuardMode.Enforce };
        Loaded("loaded", 9000, ServerStatus.Starting);
        var (target, preset) = Loaded("target", 5000, ServerStatus.Idle);

        using var result = await MakeRoom(target, preset, settings);

        Assert.False(result.Fits);
        Assert.False(result.DeviceFits);
    }

    [Fact]
    public async Task OffMode_IgnoresReserveAndHostCheck()
    {
        var agent = await AddAgentAsync();
        Loaded("loaded", 4000, agentId: agent.Id, hostMb: 15000);
        var (target, preset) = Loaded("target", 5000, ServerStatus.Idle, agentId: agent.Id, hostMb: 15000);
        await AddTelemetryAsync(agent.Id, totalMb: 16 * 1024, usedMb: 15 * 1024);

        var settings = new GatewaySettings { MemoryGuardMode = MemoryGuardMode.Off };
        using var result = await MakeRoom(target, preset, settings);

        Assert.False(result.HostMeasured);
        Assert.Equal(10_000 * Mb, result.DeviceBudgetBytes);
        // 4000 + 5000 fit in 10000 with no reserve.
        Assert.True(result.Fits);
    }
}
