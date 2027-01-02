using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using LR.Application.Pages.Api;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class RerankGatewayTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly GatewaySettings _settings = new();
    private readonly RequestQueueService _queue;
    private readonly FakeServerManager _serverManager;
    private readonly FakeRequestLogger _logger = new();
    private readonly FakeUsageService _usage = new();
    private readonly ApiKeyRequestContext _keyContext = new();
    private readonly FakeProvider _provider = new();

    public RerankGatewayTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _queue = new RequestQueueService(_settings);
        _serverManager = new FakeServerManager(_context, _provider);
    }

    public void Dispose()
    {
        _queue.Dispose();
        _context.Dispose();
        _connection.Dispose();
    }

    private (RerankGateway Gateway, ServerInstance Server, ModelPreset Preset) Setup(
        bool reranking = true, bool running = true)
    {
        var server = new ServerInstance
        {
            Name = "rerank-server",
            Engine = ServerEngine.LlamaCpp,
            IsEnabled = true,
            Status = running ? ServerStatus.Running : ServerStatus.Idle,
            IsHealthy = running,
        };
        var preset = new ModelPreset
        {
            Name = "rerank-model",
            ServerInstanceId = server.Id,
            ModelPath = "/models/reranker.gguf",
            Reranking = reranking,
            Pooling = "rank",
        };
        // Server and preset reference each other via ActivePresetId; insert in two passes.
        _context.ServerInstances.Add(server);
        _context.SaveChanges();
        preset.ServerInstanceId = server.Id;
        _context.ModelPresets.Add(preset);
        _context.SaveChanges();
        if (running)
        {
            server.ActivePresetId = preset.Id;
            _context.SaveChanges();
        }

        var routing = new RoutingEngine(_context, _serverManager, new ServerConcurrencyLimiter(), _settings, _keyContext);
        var gateway = new RerankGateway(
            NullLogger<RerankGateway>.Instance,
            _serverManager,
            new PresetManager(_context),
            routing,
            _queue,
            _logger,
            _settings,
            _keyContext,
            _usage);

        return (gateway, server, preset);
    }

    [Fact]
    public async Task RerankAsync_ForwardsBodyVerbatimAndReturnsBackendResponse()
    {
        var (gateway, _, preset) = Setup();
        var body = """{"model":"rerank-model","query":"q","documents":["a","b"],"top_n":1}""";
        _provider.Respond = _ => new RouteResponse
        {
            Payload = """{"model":"rerank-model","object":"list","usage":{"prompt_tokens":17,"total_tokens":17},"results":[{"index":1,"relevance_score":0.8}]}""",
            PromptTokensProcessed = 17,
        };

        var result = await gateway.RerankAsync(
            ApiProtocol.OpenAI, RerankGateway.Path, body, "rerank-model", body, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v1/rerank", _provider.LastEndpoint);
        Assert.Equal(body, _provider.LastPayload);
        Assert.Contains("\"relevance_score\":0.8", result.Response!.Payload);
        Assert.Equal("Rerank: 1 results, 17 prompt tokens", _logger.LastSummary);
        Assert.Equal("rerank-model", _usage.LastModel);
        Assert.Equal(17, _usage.LastPromptTokens);
        Assert.Equal(preset.Id, _usage.LastPresetId);
    }

    [Fact]
    public async Task RerankAsync_RejectsUnknownAndNonRerankModels()
    {
        var (gateway, _, _) = Setup();

        var unknown = await gateway.RerankAsync(
            ApiProtocol.OpenAI, RerankGateway.Path, "{}", "missing", "{}", CancellationToken.None);
        Assert.False(unknown.IsSuccess);
        Assert.Equal(404, unknown.StatusCode);

        var (gateway2, _, _) = SetupWithChatPreset();
        var notRerank = await gateway2.RerankAsync(
            ApiProtocol.OpenAI, RerankGateway.Path, "{}", "chat-model", "{}", CancellationToken.None);
        Assert.False(notRerank.IsSuccess);
        Assert.Equal(400, notRerank.StatusCode);
        Assert.Contains("not a rerank model", notRerank.Error);
    }

    [Fact]
    public async Task RerankAsync_ReportsClientDisconnectAndBackendErrors()
    {
        var (gateway, _, _) = Setup();
        _provider.Respond = _ => throw new HttpRequestException("bad request", null, System.Net.HttpStatusCode.BadRequest);

        var result = await gateway.RerankAsync(
            ApiProtocol.OpenAI, RerankGateway.Path, "{}", "rerank-model", "{}", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(400, result.StatusCode);
    }

    private (RerankGateway Gateway, ServerInstance Server, ModelPreset Preset) SetupWithChatPreset()
    {
        var server = new ServerInstance
        {
            Name = "chat-server",
            Engine = ServerEngine.LlamaCpp,
            IsEnabled = true,
            Status = ServerStatus.Running,
            IsHealthy = true,
        };
        var preset = new ModelPreset
        {
            Name = "chat-model",
            ServerInstanceId = server.Id,
            ModelPath = "/models/chat.gguf",
        };
        _context.ServerInstances.Add(server);
        _context.SaveChanges();
        preset.ServerInstanceId = server.Id;
        _context.ModelPresets.Add(preset);
        _context.SaveChanges();
        server.ActivePresetId = preset.Id;
        _context.SaveChanges();

        var routing = new RoutingEngine(_context, _serverManager, new ServerConcurrencyLimiter(), _settings, _keyContext);
        var gateway = new RerankGateway(
            NullLogger<RerankGateway>.Instance,
            _serverManager,
            new PresetManager(_context),
            routing,
            _queue,
            _logger,
            _settings,
            _keyContext,
            _usage);
        return (gateway, server, preset);
    }

    private sealed class FakeProvider : IBackendProvider
    {
        public Func<string, RouteResponse?> Respond { get; set; } = _ => new RouteResponse { Payload = "{}" };
        public string? LastEndpoint { get; private set; }
        public string? LastPayload { get; private set; }

        public ServerEngine Engine => ServerEngine.LlamaCpp;
        public Task<bool> StartProcessAsync(ModelPreset preset, int? port = null, Func<StartupProgressEvent, Task>? onProgress = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StopProcessAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RestartProcessAsync(ModelPreset preset, int? port = null, Func<StartupProgressEvent, Task>? onProgress = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RouteResponse?> SendRequestAsync(string payload, ApiProtocol protocol = ApiProtocol.OpenAI, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RouteResponse?> SendRawRequestAsync(string endpoint, string payload, CancellationToken cancellationToken = default)
        {
            LastEndpoint = endpoint;
            LastPayload = payload;
            return Task.FromResult(Respond(payload));
        }
        public IAsyncEnumerable<RouteStreamChunk> SendStreamRequestAsync(string payload, ApiProtocol protocol = ApiProtocol.OpenAI, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Configure(BackendConfigData configData) { }
        public void SetServerInstance(ServerInstance? instance) { }
        public string? GetStartCommand(ModelPreset preset, int? port = null) => null;
    }

    private sealed class FakeServerManager(LRDbContext context, IBackendProvider provider) : IServerManager
    {
        public Task<bool> TryAutoStartAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> RestartWithPresetAsync(Guid instanceId, Guid presetId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ServerInstance?> GetHealthAsync(Guid instanceId) => Task.FromResult(context.ServerInstances.Find(instanceId));
        public IReadOnlyList<ServerInstance> GetAllInstances() => context.ServerInstances.ToList();
        public Task<IReadOnlyList<ServerInstance>> GetAllInstancesAsync() => Task.FromResult<IReadOnlyList<ServerInstance>>(GetAllInstances());
        public IBackendProvider? GetProvider(Guid instanceId) => provider;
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

    private sealed class FakeRequestLogger : IApiRequestLogger
    {
        public string? LastSummary { get; private set; }
        public bool IsEnabled => true;
        public Task<Guid> LogIncomingAsync(ApiProtocol protocol, string endpointPath, string incomingPayload, string? modelName) => Task.FromResult(Guid.NewGuid());
        public Task LogTranslatedPayloadAsync(Guid logId, string translatedPayload) => Task.CompletedTask;
        public Task LogBackendResponseAsync(Guid logId, string? backendPayload) => Task.CompletedTask;
        public Task LogCompletionAsync(Guid logId, ServerInstance? server, ModelPreset? preset, RouteResponse? routeResponse, int statusCode, string? outgoingSummary, bool isStreaming, bool wasQueued, double? queueWaitMs = null)
        {
            LastSummary = outgoingSummary;
            return Task.CompletedTask;
        }
        public Task LogResponseIdAsync(Guid logId, string responseId) => Task.CompletedTask;
        public Task LogErrorAsync(Guid logId, string errorMessage, int? statusCode = null, bool wasQueued = false, double? queueWaitMs = null) => Task.CompletedTask;
        public Task<(List<ApiRequestLog> Logs, long TotalCount)> GetRecentLogsAsync(int count, ApiProtocol? protocolFilter = null, DateTimeOffset? from = null) => throw new NotImplementedException();
        public Task<ApiRequestLog?> GetByIdAsync(Guid id) => throw new NotImplementedException();
        public Task<long> DeleteOlderThanAsync(DateTimeOffset cutoff) => throw new NotImplementedException();
        public Task<(long TotalToday, long OpenAIToday, long ClaudeToday, long OllamaToday, double AvgLatencyMs)> GetSummaryStatsAsync() => throw new NotImplementedException();
    }

    private sealed class FakeUsageService : IApiKeyUsageService
    {
        public string? LastModel { get; private set; }
        public Guid? LastPresetId { get; private set; }
        public long LastPromptTokens { get; private set; }
        public Task RecordAsync(Guid? apiKeyId, string modelName, Guid? presetId, long promptTokens, long generatedTokens, DateTimeOffset? at = null)
        {
            LastModel = modelName;
            LastPresetId = presetId;
            LastPromptTokens = promptTokens;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ApiKeyUsageReportRow>> GetReportAsync(UsageReportQuery query) => throw new NotImplementedException();
    }
}
