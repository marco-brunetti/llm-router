using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Wrapper;
using LR.Providers;

namespace LR.Core.Tests.Services;

/// <summary>
/// Covers <see cref="RoutingEngine"/>'s preset fallback chain: when it kicks in (primary
/// errored, or primary busy with the fallback already loaded), when it must not (key scoping,
/// same-server fallbacks), and that the request is retargeted at the preset that serves it —
/// plus the modality guard that keeps chat and image requests on their own kind of server.
/// </summary>
public class RoutingEngineFallbackTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly FakeServerManager _serverManager;
    private readonly ApiKeyRequestContext _keyContext = new();

    public RoutingEngineFallbackTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _serverManager = new FakeServerManager(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private RoutingEngine Engine(IEngineCatalog? engines = null, IRemoteWrapperConnector? connector = null) =>
        new(_context, _serverManager, new ServerConcurrencyLimiter(), new GatewaySettings(), _keyContext, engines, connector);

    /// <summary>The real engine catalog — llama.cpp and Strata are text, stable-diffusion.cpp is image.</summary>
    private static IEngineCatalog Catalog() =>
        new ServiceCollection().AddBackendEngines()
            .BuildServiceProvider().GetRequiredService<IEngineCatalog>();

    private ServerInstance Server(string name, ServerStatus status, bool healthy = true, ServerEngine engine = ServerEngine.LlamaCpp)
    {
        var s = new ServerInstance { Name = name, Status = status, IsHealthy = healthy, Engine = engine };
        _context.ServerInstances.Add(s);
        _context.SaveChanges();
        return s;
    }

    private ModelPreset Preset(string name, ServerInstance server, ModelPreset? fallback = null)
    {
        var p = new ModelPreset { Name = name, ServerInstanceId = server.Id, ModelPath = $"/{name}.gguf", FallbackPresetId = fallback?.Id };
        _context.ModelPresets.Add(p);
        _context.SaveChanges();
        return p;
    }

    private static void Load(ServerInstance server, ModelPreset preset)
    {
        server.Status = ServerStatus.Running;
        server.IsHealthy = true;
        server.ActivePresetId = preset.Id;
    }

    [Fact]
    public async Task UnavailableModel_IsRejectedUntilRescanned()
    {
        var s1 = Server("s1", ServerStatus.Running);
        var a = Preset("a", s1);
        a.IsModelAvailable = false;
        a.ModelUnavailableReason = "N:\\models\\a.gguf: Drive or mount point unavailable: N:\\";
        _context.SaveChanges();
        Load(s1, a);

        var ex = await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine().RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));
        Assert.Contains("unavailable", ex.Message);
        Assert.Contains("N:\\", ex.Message);
    }

    [Fact]
    public async Task PrimaryHealthy_ServesPrimary()
    {
        var s1 = Server("s1", ServerStatus.Running);
        var s2 = Server("s2", ServerStatus.Running);
        var b = Preset("b", s2);
        var a = Preset("a", s1, fallback: b);
        Load(s1, a);
        Load(s2, b);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };
        using var decision = await Engine().RouteAsync(request);

        Assert.Equal(s1.Id, decision?.Server.Id);
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task SameNameReplicas_PopulateCandidatePresetIds()
    {
        var s1 = Server("s1", ServerStatus.Running);
        var s2 = Server("s2", ServerStatus.Running);
        var a1 = Preset("a", s1);
        var a2 = Preset("a", s2);
        Load(s1, a1);
        Load(s2, a2);

        var request = new RouteRequest { ModelName = "a", PresetId = a1.Id };
        using var decision = await Engine().RouteAsync(request);

        Assert.NotNull(decision);
        Assert.Equal(2, request.CandidatePresetIds.Count);
        Assert.Contains(a1.Id, request.CandidatePresetIds);
        Assert.Contains(a2.Id, request.CandidatePresetIds);
    }

    [Fact]
    public async Task PrimaryErrored_LoadedFallbackServes_AndRequestIsRetargeted()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Running);
        var b = Preset("b", s2);
        var a = Preset("a", s1, fallback: b);
        Load(s2, b);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };
        using var decision = await Engine().RouteAsync(request);

        Assert.Equal(s2.Id, decision?.Server.Id);
        Assert.Equal(b.Id, request.PresetId);
    }

    [Fact]
    public async Task PrimaryErrored_IdleFallbackIsStarted_AndRequestWaitsForIt()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Idle, healthy: false);
        var b = Preset("b", s2);
        var a = Preset("a", s1, fallback: b);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };
        var decision = await Engine().RouteAsync(request);

        Assert.Null(decision);
        Assert.Contains(s2.Id, _serverManager.AutoStarted);
        Assert.Equal(b.Id, s2.ActivePresetId);
        Assert.Equal(b.Id, request.PresetId);
        Assert.Contains(b.Id, request.CandidatePresetIds);
    }

    [Fact]
    public async Task PrimaryStarting_IdleFallbackIsNotStarted()
    {
        var s1 = Server("s1", ServerStatus.Starting, healthy: false);
        var s2 = Server("s2", ServerStatus.Idle, healthy: false);
        var b = Preset("b", s2);
        var a = Preset("a", s1, fallback: b);
        s1.ActivePresetId = a.Id;

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };
        var decision = await Engine().RouteAsync(request);

        Assert.Null(decision);
        Assert.DoesNotContain(s2.Id, _serverManager.AutoStarted);
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task PrimaryStarting_DoesNotUseLoadedFallback()
    {
        // A primary that is already starting is not "unavailable" — the request queues for it
        // instead of being sent to a fallback chain.
        var s1 = Server("s1", ServerStatus.Starting, healthy: false);
        var s2 = Server("s2", ServerStatus.Idle, healthy: false);
        var s3 = Server("s3", ServerStatus.Running);
        var c = Preset("c", s3);
        var b = Preset("b", s2, fallback: c);
        var a = Preset("a", s1, fallback: b);
        s1.ActivePresetId = a.Id;
        Load(s3, c);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };
        using var decision = await Engine().RouteAsync(request);

        Assert.Null(decision);
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task FallbackNotAllowedForApiKey_IsSkipped_AndModelIsUnavailable()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Running);
        var b = Preset("b", s2);
        var a = Preset("a", s1, fallback: b);
        Load(s2, b);
        _keyContext.CurrentKey = new ApiKey { AllowAllModels = false, AllowedPresets = [new ApiKeyModelPreset { ModelPresetId = a.Id }] };

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };

        await Assert.ThrowsAsync<ModelUnavailableException>(() => Engine().RouteAsync(request));
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task FallbackOnSameServer_IsSkipped_AndModelIsUnavailable()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var b = Preset("b", s1);
        var a = Preset("a", s1, fallback: b);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };

        await Assert.ThrowsAsync<ModelUnavailableException>(() => Engine().RouteAsync(request));
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task FallbackCycle_Terminates_AndModelIsUnavailable()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Error, healthy: false);
        var a = Preset("a", s1);
        var b = Preset("b", s2, fallback: a);
        a.FallbackPresetId = b.Id;
        _context.SaveChanges();

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };

        await Assert.ThrowsAsync<ModelUnavailableException>(() => Engine().RouteAsync(request));
    }

    [Fact]
    public async Task Alias_ResolvesToPreset()
    {
        var s1 = Server("s1", ServerStatus.Running);
        var a = Preset("a", s1);
        a.Aliases = "gpt-*";
        _context.SaveChanges();
        Load(s1, a);

        using var decision = await Engine().RouteAsync(new RouteRequest { ModelName = "gpt-4o" });

        Assert.Equal(s1.Id, decision?.Server.Id);
    }

    [Fact]
    public async Task ChatRequest_ForImagePreset_IsRejected()
    {
        var sd = Server("sd", ServerStatus.Running, engine: ServerEngine.StableDiffusionCpp);
        var img = Preset("img", sd);
        Load(sd, img);

        var ex = await Assert.ThrowsAsync<ModelModalityMismatchException>(() => Engine(Catalog()).RouteAsync(new RouteRequest { ModelName = "img" }));
        Assert.Contains("/v1/images/generations", ex.Message);
    }

    [Fact]
    public async Task ImageRequest_ForImagePreset_Routes()
    {
        var sd = Server("sd", ServerStatus.Running, engine: ServerEngine.StableDiffusionCpp);
        var img = Preset("img", sd);
        Load(sd, img);

        using var decision = await Engine(Catalog()).RouteAsync(new RouteRequest { ModelName = "img", PresetId = img.Id, Modality = EngineModality.Image });

        Assert.Equal(sd.Id, decision?.Server.Id);
    }

    [Fact]
    public async Task UnknownChatModel_ReturnsNotFound_AndDoesNotAutoStartAnything()
    {
        var runningSd = Server("sd1", ServerStatus.Running, engine: ServerEngine.StableDiffusionCpp);
        Load(runningSd, Preset("img1", runningSd));
        var idleSd = Server("sd2", ServerStatus.Idle, healthy: false, engine: ServerEngine.StableDiffusionCpp);
        Preset("img2", idleSd);
        var idleLlm = Server("llm", ServerStatus.Idle, healthy: false);
        Preset("chat", idleLlm);

        await Assert.ThrowsAsync<ModelNotFoundException>(() =>
            Engine(Catalog()).RouteAsync(new RouteRequest { ModelName = "no-such-model" }));

        Assert.Empty(_serverManager.AutoStarted);
    }

    [Fact]
    public async Task DisabledReplica_IsUnavailable_AndNotStarted()
    {
        var s1 = Server("s1", ServerStatus.Idle, healthy: false);
        s1.IsEnabled = false;
        _context.SaveChanges();
        var a = Preset("a", s1);
        s1.ActivePresetId = a.Id;
        _context.SaveChanges();

        await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine().RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));

        Assert.DoesNotContain(s1.Id, _serverManager.AutoStarted);
    }

    [Fact]
    public async Task BatchPreset_IsNeverColdStartedByNormalTraffic()
    {
        var s1 = Server("s1", ServerStatus.Idle, healthy: false);
        var a = Preset("a", s1);
        a.AdmissionClass = ModelAdmissionClass.Batch;
        s1.ActivePresetId = a.Id;
        _context.SaveChanges();

        await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine().RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));

        Assert.DoesNotContain(s1.Id, _serverManager.AutoStarted);
    }

    [Fact]
    public async Task Fallback_OfOtherModality_IsSkipped_AndModelIsUnavailable()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var sd = Server("sd", ServerStatus.Running, engine: ServerEngine.StableDiffusionCpp);
        var img = Preset("img", sd);
        var a = Preset("a", s1, fallback: img);
        Load(sd, img);

        var request = new RouteRequest { ModelName = "a", PresetId = a.Id };

        await Assert.ThrowsAsync<ModelUnavailableException>(() => Engine(Catalog()).RouteAsync(request));
        Assert.Equal(a.Id, request.PresetId);
    }

    [Fact]
    public async Task AllReplicasErrored_ThrowsModelUnavailable_InsteadOfQueueing()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Error, healthy: false);
        var a1 = Preset("a", s1);
        var a2 = Preset("a", s2);

        var ex = await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine().RouteAsync(new RouteRequest { ModelName = "a", PresetId = a1.Id }));

        Assert.Contains(a1.Name, ex.Message);
        Assert.Contains(s1.Id, _serverManager.AutoStarted);
        Assert.Contains(s2.Id, _serverManager.AutoStarted);
    }

    [Fact]
    public async Task CrashDuringColdStart_ThrowsModelUnavailable_InsteadOfQueueing()
    {
        var s1 = Server("s1", ServerStatus.Idle, healthy: false);
        var a = Preset("a", s1);
        s1.ActivePresetId = a.Id;
        _context.SaveChanges();

        // The background start crashes after routing took its snapshot: the replica flips to
        // Error before the request could be enqueued.
        _serverManager.OnAutoStart = id =>
        {
            _context.ServerInstances.Find(id)!.Status = ServerStatus.Error;
            return false;
        };

        await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine().RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));

        Assert.Contains(s1.Id, _serverManager.AutoStarted);
    }

    [Fact]
    public async Task ReplicaMemoryRejected_FallsBackToNextReplica()
    {
        var gpu = Server("gpu", ServerStatus.Idle);
        gpu.Priority = 0;
        var cpu = Server("cpu", ServerStatus.Running);
        cpu.Priority = 10;
        var fast = Preset("embed", gpu);
        fast.Priority = 0;
        var slow = Preset("embed", cpu);
        slow.Priority = 10;
        Load(cpu, slow);
        _context.SaveChanges();
        _serverManager.OnAutoStart = id =>
            throw new MemoryBudgetExceededException("device VRAM budget exceeded");

        var request = new RouteRequest { ModelName = "embed", PresetId = fast.Id };
        using var decision = await Engine().RouteAsync(request);

        Assert.Equal(cpu.Id, decision?.Server.Id);
        Assert.Equal(slow.Id, request.PresetId);
        Assert.Contains(gpu.Id, _serverManager.AutoStarted);
        Assert.Contains(fast.Id, request.CandidatePresetIds);
        Assert.Contains(slow.Id, request.CandidatePresetIds);
    }

    [Fact]
    public async Task OneReplicaStarting_StillQueues()
    {
        var s1 = Server("s1", ServerStatus.Error, healthy: false);
        var s2 = Server("s2", ServerStatus.Starting, healthy: false);
        var a1 = Preset("a", s1);
        var a2 = Preset("a", s2);
        s2.ActivePresetId = a2.Id;
        _context.SaveChanges();

        var request = new RouteRequest { ModelName = "a", PresetId = a1.Id };
        var decision = await Engine().RouteAsync(request);

        Assert.Null(decision);
        Assert.Equal(a2.Id, request.PresetId);
    }

    [Fact]
    public async Task ReplicaOnStandbyNode_IsUnavailable_WithNodeStateReason()
    {
        var agent = new RemoteAgent
        {
            Name = "rtx4070",
            HandoffTargetName = "Home main",
            HandoffTargetUrl = "http://192.168.50.1:5053",
            HandoffStartedAt = DateTime.UtcNow.AddMinutes(-2),
            HandoffCompletedAt = DateTime.UtcNow.AddMinutes(-1),
        };
        _context.RemoteAgents.Add(agent);
        _context.SaveChanges();
        var s1 = Server("s1", ServerStatus.Idle, healthy: false);
        s1.AgentId = agent.Id;
        _context.SaveChanges();
        var a = Preset("a", s1);
        s1.ActivePresetId = a.Id;
        _context.SaveChanges();

        var ex = await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine(connector: new FakeConnector()).RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));

        Assert.Contains("on standby", ex.Message);
        Assert.Contains("Home main", ex.Message);
        Assert.DoesNotContain(s1.Id, _serverManager.AutoStarted);
    }

    [Fact]
    public async Task ReplicaOnMovingNode_IsUnavailable_WithMovingReason()
    {
        var agent = new RemoteAgent
        {
            Name = "rtx4070",
            HandoffTargetName = "Standalone 4070 main",
            HandoffStartedAt = DateTime.UtcNow,
        };
        _context.RemoteAgents.Add(agent);
        _context.SaveChanges();
        var s1 = Server("s1", ServerStatus.Running);
        s1.AgentId = agent.Id;
        _context.SaveChanges();
        var a = Preset("a", s1);
        Load(s1, a);
        _context.SaveChanges();

        var ex = await Assert.ThrowsAsync<ModelUnavailableException>(() =>
            Engine(connector: new FakeConnector()).RouteAsync(new RouteRequest { ModelName = "a", PresetId = a.Id }));

        Assert.Contains("moving", ex.Message);
        Assert.Contains("Standalone 4070 main", ex.Message);
    }

    [Fact]
    public async Task UnavailableReplica_IsSkipped_WhenAnotherReplicaNodeIsOnline()
    {
        var offlineAgent = new RemoteAgent { Name = "offline", HandoffCompletedAt = DateTime.UtcNow, HandoffStartedAt = DateTime.UtcNow };
        var onlineAgent = new RemoteAgent { Name = "online" };
        _context.RemoteAgents.AddRange(offlineAgent, onlineAgent);
        _context.SaveChanges();
        var s1 = Server("s1", ServerStatus.Running);
        s1.AgentId = offlineAgent.Id;
        var s2 = Server("s2", ServerStatus.Running);
        s2.AgentId = onlineAgent.Id;
        _context.SaveChanges();
        var a1 = Preset("a", s1);
        var a2 = Preset("a", s2);
        Load(s1, a1);
        Load(s2, a2);
        _context.SaveChanges();

        var request = new RouteRequest { ModelName = "a", PresetId = a1.Id };
        using var decision = await Engine(connector: new FakeConnector(onlineAgent.Id)).RouteAsync(request);

        Assert.Equal(s2.Id, decision?.Server.Id);
        Assert.Equal(a2.Id, request.PresetId);
        Assert.DoesNotContain(a1.Id, request.CandidatePresetIds);
    }

    private sealed class FakeConnector(params Guid[] online) : IRemoteWrapperConnector
    {
        private readonly HashSet<Guid> _online = [.. online];
        public bool IsAgentOnline(Guid agentId) => _online.Contains(agentId);
        public Task<IWrapperTransport?> AttachAsync(Guid agentId, Guid instanceId, bool launch, CancellationToken ct) =>
            Task.FromResult<IWrapperTransport?>(null);
    }

    /// <summary>
    /// Serves instances straight from the test's DbContext (tracked entities, so status changes
    /// made by the engine are visible to the test) and records auto-starts without starting
    /// anything. No providers are registered, so every reservation is a no-op lease.
    /// </summary>
    private sealed class FakeServerManager(LRDbContext context) : IServerManager
    {
        public List<Guid> AutoStarted { get; } = [];

        /// <summary>Optional side effect for a simulated cold start (e.g. flipping to Error).</summary>
        public Func<Guid, bool>? OnAutoStart { get; set; }

        public Task<bool> TryAutoStartAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            AutoStarted.Add(instanceId);
            return Task.FromResult(OnAutoStart?.Invoke(instanceId) ?? false);
        }

        public Task<bool> RestartWithPresetAsync(Guid instanceId, Guid presetId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ServerInstance?> GetHealthAsync(Guid instanceId) => Task.FromResult(context.ServerInstances.Find(instanceId));
        public IReadOnlyList<ServerInstance> GetAllInstances() => context.ServerInstances.ToList();
        public Task<IReadOnlyList<ServerInstance>> GetAllInstancesAsync() => Task.FromResult(GetAllInstances());
        public IBackendProvider? GetProvider(Guid instanceId) => null;

        public Task<ServerInstance> CreateInstanceAsync(string name, ServerEngine engine, BackendConfigData configData, int? port = null, int priority = 0) => throw new NotImplementedException();
        public Task<bool> StartAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> StartWithPresetAsync(Guid instanceId, Guid presetId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<BackendConfig> UpdateBackendConfigAsync(Guid instanceId, BackendConfigData configData) => throw new NotImplementedException();
        public Task<string?> GetStartCommandAsync(Guid instanceId) => throw new NotImplementedException();
        public Task StopAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateHealthAsync(Guid instanceId, bool isHealthy) => throw new NotImplementedException();
        public Task<bool> TryReattachAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
