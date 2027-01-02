using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.Development;
using LR.Providers;
using LR.Application.Services;
using LR.Application.Services.Assistant;
using LR.Application.Pages.Api;
using LR.Application.Agents;

// Force invariant number/date formatting on every thread this process creates — including
// Kestrel's request-handling threads — regardless of the host OS's regional settings. Without
// this, ASP.NET Core's form model binder parses "." decimal fields (Temperature, TopP, MinP,
// and every other float/double in the app) using CultureInfo.CurrentCulture, which on a machine
// whose Windows "Region" (not display language) uses a comma decimal separator silently rejects
// any decimal value typed into those fields with a "not valid" ModelState error.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

// `--migrate-only` prepares a database (schema + the AgentSettings row) and exits without
// binding a port or reconciling wrappers. It is used by the site installer's database phase.
// Strip it before the host builder parses the command line (a bare `--flag` has no value pair).
var migrateOnly = args.Any(a => string.Equals(a, "--migrate-only", StringComparison.OrdinalIgnoreCase));
if (migrateOnly)
{
    args = args.Where(a => !string.Equals(a, "--migrate-only", StringComparison.OrdinalIgnoreCase)).ToArray();
}

var builder = WebApplication.CreateBuilder(args);

// Windows Service support — no-ops when launched standalone (console/dotnet run);
// when launched by the Service Control Manager it fixes the content root (which would
// otherwise default to C:\Windows\System32) and swaps in a service-aware lifetime.
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "LLMRouter";
});

if (OperatingSystem.IsWindows())
{
    // Console logging isn't visible when running as a service, so also write to the
    // Windows Event Log.
    AddEventLogging(builder.Logging);
}

// Razor Pages with vertical slice structure
builder.Services.AddRazorPages();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    // Audio/image uploads for transcription and the Playground media endpoints.
    options.MultipartBodyLengthLimit = 512L * 1024 * 1024;
    options.ValueCountLimit = 2048;
    options.ValueLengthLimit = int.MaxValue;
});

// SignalR for real-time server lifecycle events
builder.Services.AddSignalR();

// --- EF Core / SQLite persistence ---
// LR_DB_PATH lets the installer migrate/bootstrap a scratch database without touching the live
// one. Unset, the historical BaseDirectory/data/lr.db location is used (no behavior change).
var dbPath = Environment.GetEnvironmentVariable("LR_DB_PATH");
if (string.IsNullOrWhiteSpace(dbPath))
{
    dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "lr.db");
}
dbPath = Path.GetFullPath(dbPath);
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
var connectionString = $"Data Source={dbPath}";
builder.Services.AddDbContext<LRDbContext>(options => options.UseSqlite(connectionString));

// Guided Development Phase 1: local admin token file (mode 600, beside the DB) + scoped ledger.
var developmentAdminTokens = new DevelopmentAdminTokenStore(dbPath);
builder.Services.AddSingleton(developmentAdminTokens);
builder.Services.AddScoped<DevelopmentService>();
builder.Services.AddScoped<LR.Application.Services.DevelopmentPageAuth>();
builder.Services.AddScoped<LR.Application.Services.DevelopmentHostInstaller>();

// Provider registry (Singleton — holds runtime IBackendProvider references across scopes)
builder.Services.AddSingleton<ProviderRegistry>();

// Live throughput tracker (Singleton — every provider instance reports into the same per-server
// state so parallel streams on one engine are aggregated; no database access).
builder.Services.AddSingleton<LR.Core.Interfaces.ILiveSpeedTracker, LR.Core.Services.LiveSpeedTracker>();

// Bounded Prometheus counters/histograms recorded on request/queue/cold-start/admission paths.
builder.Services.AddSingleton<LR.Core.Services.RouterMetrics>();

// Core services (Scoped — need DbContext access per request)
builder.Services.AddScoped<IServerManager, ServerManager>();
builder.Services.AddScoped<IPresetManager, PresetManager>();
builder.Services.AddScoped<IStatisticsService, StatisticsService>();
builder.Services.AddScoped<INodeTelemetryService, LR.Core.Services.NodeTelemetryService>();
builder.Services.AddSingleton<LR.Application.Services.NodeTelemetryRecorder>();
builder.Services.AddScoped<IApiKeyUsageService, ApiKeyUsageService>();
builder.Services.AddScoped<IRoutingEngine, RoutingEngine>();

// API key authentication (Scoped — need DbContext for validation, and per-request state for scoping)
builder.Services.AddScoped<IApiKeyManager, ApiKeyManager>();
builder.Services.AddScoped<IApiKeyRequestContext, ApiKeyRequestContext>();

// GGUF metadata reader (Singleton — stateless file reader)
builder.Services.AddSingleton<IGgufMetadataReader, GgufMetadataReader>();

// Chat-template free-variable extractor (Singleton — stateless pure-function lexer)
builder.Services.AddSingleton<IChatTemplateVariableExtractor, ChatTemplateVariableExtractor>();

// Compute device inventory (Singleton — stateless WMI wrapper). ComputeDeviceService
// checks OperatingSystem.IsWindows() itself at each call site, so it's safe to register
// unconditionally; the pragma silences the platform-compat analyzer's false positive on the
// constructor reference here.
#pragma warning disable CA1416
builder.Services.AddSingleton<IComputeDeviceService, ComputeDeviceService>();
#pragma warning restore CA1416

// SignalR progress publisher (bridges LR.Core and LR.Application)
builder.Services.AddScoped<LR.Core.Interfaces.ISignalRProgressPublisher, SignalRProgressPublisher>();

// SignalR stats publisher (bridges LR.Core and LR.Application)
builder.Services.AddScoped<LR.Core.Interfaces.IStatHubPublisher, StatHubPublisher>();

// --- Model library (registry + Hugging Face integration) ---
// Root folder / HF token are UI-controlled settings the app writes at runtime, so they're
// persisted to the DB (single-row table) rather than appsettings.json — see
// ModelLibrarySettingsService.
builder.Services.AddSingleton<IModelLibrarySettingsService, ModelLibrarySettingsService>();
builder.Services.AddScoped<IModelLibrary, ModelLibraryManager>();
builder.Services.AddHttpClient<IHuggingFaceClient, HuggingFaceClient>(client =>
{
    // Downloads can take a long time; cancellation is controlled by the caller's CancellationToken
    // instead of a fixed client timeout (see ModelDownloadService).
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip,
});
builder.Services.AddSingleton<IModelDownloadProgressPublisher, ModelDownloadProgressPublisher>();
builder.Services.AddSingleton<ModelDownloadService>();

// --- Engine builds (managed llama.cpp releases + compile recipes) ---
// Builds root / GitHub token are UI-controlled settings persisted to a single-row table, same as
// the model library. GitHubReleaseClient is a typed HttpClient with an infinite timeout so large
// asset downloads are bounded only by the caller's CancellationToken (see EngineBuildService).
builder.Services.AddSingleton<IEngineBuildSettingsService, EngineBuildSettingsService>();
builder.Services.AddHttpClient<IGitHubClient, GitHubReleaseClient>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip,
});
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.LlamaCppInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.StrataInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.SdCppInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.VllmInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.TensorFoldInstallHandler>();
builder.Services.AddHttpClient(VllmRecipeClient.HttpClientName, client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("llm-router");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
});
builder.Services.AddSingleton<IVllmRecipeClient, VllmRecipeClient>();
builder.Services.AddScoped<IVllmModelLibrary, VllmModelLibrary>();
builder.Services.AddScoped<IEngineBuildManager, EngineBuildManager>();
builder.Services.AddSingleton<EngineBuildService>();
builder.Services.AddScoped<LR.Application.Services.EngineBuildReconciliationService>();

// Boot-time reconciliation for presets whose model file isn't in the registry yet
// (Scoped — needs DbContext; invoked explicitly below, not a BackgroundService).
builder.Services.AddScoped<ModelLibraryReconciliationService>();

// Picks up engine installs and model files other router instances put in a shared install root or
// model root, and links models to their Hugging Face repo (startup + every few minutes, or "Scan now").
builder.Services.AddScoped<SharedLibraryDiscovery>();
builder.Services.AddHostedService<LR.Application.Services.SharedLibrarySyncService>();

// Logging & auto-restart services (Scoped — need DbContext access per request)
builder.Services.AddScoped<IServerLogService, LR.Core.Services.ServerLogService>();
builder.Services.AddScoped<IAutoRestartService, AutoRestartService>();

// Boot-time reconciliation for wrapper processes that outlived a previous router process
// (Scoped — needs DbContext; invoked explicitly below, not a BackgroundService).
builder.Services.AddScoped<LR.Application.Services.WrapperReconciliationService>();

// API Request Logger (Scoped — needs DbContext for reads/writes)
builder.Services.AddScoped<IApiRequestLogger, ApiRequestLogger>();

// Generated Playground audio/image/video files on local data disk
builder.Services.AddSingleton<PlaygroundMediaStore>();
builder.Services.AddHostedService<PlaygroundMediaCleanupService>();

// File-based benchmark registry (benchmarks/ in the checkout; optional config/env override)
var benchmarkRegistryRoot = builder.Configuration["BenchmarkRegistry:RootPath"];
var benchmarkArtifactRoot = builder.Configuration["BenchmarkRegistry:ArtifactRoot"];
builder.Services.AddSingleton<IBenchmarkRegistryService>(_ =>
    new BenchmarkRegistryService(benchmarkRegistryRoot, benchmarkArtifactRoot));

// Responses API conversation-chain reconstruction (Scoped — needs DbContext) and the
// singleton registry of in-flight background responses' cancellation tokens.
builder.Services.AddScoped<ResponseChainBuilder>();
builder.Services.AddSingleton<IBackgroundResponseRegistry, BackgroundResponseRegistry>();

// Supported server engines (llama.cpp, Strata, ...) and the provider factory that creates them
builder.Services.AddBackendEngines();

// --- In-page router assistant ---
builder.Services.Configure<AssistantOptions>(builder.Configuration.GetSection("Assistant"));
builder.Services.AddHttpClient("AssistantLocal", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddHttpClient("AssistantOpenCode", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<AssistantAdminAuth>();
builder.Services.AddSingleton<AssistantConversationStore>();
builder.Services.AddSingleton<AssistantActionStore>();
builder.Services.AddSingleton<AssistantToolRegistry>();
builder.Services.AddSingleton<AssistantSourceSearchService>();
builder.Services.AddSingleton<AssistantContextBuilder>();
builder.Services.AddSingleton<AssistantAuditService>();
builder.Services.AddSingleton<LocalGatewayAssistantModel>();
builder.Services.AddSingleton<OpenCodeApiAssistantModel>();
builder.Services.AddSingleton<RouterAssistantService>();

// --- Gateway configuration ---
var gatewaySettings = builder.Configuration.GetSection("Gateway").Get<GatewaySettings>() ?? new GatewaySettings();
builder.Services.AddSingleton(gatewaySettings);
builder.Services.Configure<GatewaySettings>(builder.Configuration.GetSection("Gateway"));

// The admin UI (Razor pages, SignalR hubs, static assets) always listens on Gateway:Port.
// Routing/protocol endpoints (/v1/*, Ollama /api/*) listen there too unless Gateway:RoutingPort
// is set to a different value, in which case they get their own listener — so the routing API
// can be exposed externally without also exposing the admin dashboard.
var routingPort = gatewaySettings.RoutingPort > 0 ? gatewaySettings.RoutingPort : gatewaySettings.Port;
var splitRoutingPort = routingPort != gatewaySettings.Port;

// Configure Kestrel for long-running inference requests
builder.WebHost.ConfigureKestrel(options =>
{
    // Keep alive settings for long SSE/streaming connections
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);

    if (gatewaySettings.Port > 0)
    {
        options.ListenAnyIP(gatewaySettings.Port);
    }

    if (splitRoutingPort && routingPort > 0)
    {
        options.ListenAnyIP(routingPort);
    }
});

// Request queue (singleton - holds the Channel)
builder.Services.AddSingleton<IRequestQueueService, RequestQueueService>();

// Per-server parallel-request limiter (singleton — in-flight counts are shared across scopes)
builder.Services.AddSingleton<IServerConcurrencyLimiter, ServerConcurrencyLimiter>();

// Serializes start/restart transitions per server (singleton — process-wide).
builder.Services.AddSingleton<ServerLifecycleGate>();

// Enable/disable + drain lifecycle (scoped — needs DbContext and the server manager).
builder.Services.AddScoped<ServerLifecycleService>();

// Protocol handlers (scoped — need DbContext access via preset manager)
builder.Services.AddScoped<LR.Application.Pages.Api.EmbeddingsGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.RerankGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.ImagesGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.AudioGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.RealtimeGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.SystemOneGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.OpenAiHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.ClaudeHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.OllamaHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.ResponsesHandler>();

// Background services
builder.Services.AddHostedService<ServerHealthMonitorService>();
builder.Services.AddHostedService<LR.Application.Services.RequestDispatcherService>();
builder.Services.AddHostedService<LR.Application.Services.ServerLoadBroadcastService>();
builder.Services.AddHostedService<LR.Application.Services.ModelTransferLogService>();
builder.Services.AddHostedService<LR.Application.Services.IdleUnloadService>();
builder.Services.AddHostedService<LR.Application.Services.ServerDrainService>();

// Router-wide SYCL keep-alive for headless Intel GPUs on Windows (opt-in via settings).
builder.Services.AddSingleton<ISyclKeepAliveSettingsService, SyclKeepAliveSettingsService>();
builder.Services.AddSingleton<LR.Application.Services.SyclKeepAliveService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LR.Application.Services.SyclKeepAliveService>());

// --- Remote agents (LR.Agent on other machines: backends, engines and models there) ---
// The connection manager holds every live agent WebSocket and is also the remote wrapper
// connector the providers' process managers use for servers that run on an agent.
builder.Services.AddSingleton<AgentPackageCatalog>();
builder.Services.AddSingleton<AgentSettingsService>();
builder.Services.AddSingleton<AgentConnectionManager>();
builder.Services.AddSingleton<IRemoteWrapperConnector>(sp => sp.GetRequiredService<AgentConnectionManager>());
builder.Services.AddSingleton<ModelAvailabilityService>();
builder.Services.AddSingleton<AgentDeploymentService>();

// Retention cleanup for request logs (runs hourly)
builder.Services.AddHostedService<RetentionCleanupService>();

var app = builder.Build();

// Ensure database is created and migrations are applied on startup
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
    context.Database.Migrate();

    if (migrateOnly)
    {
        // First use creates the single AgentSettings row (and its enrollment token).
        await scope.ServiceProvider.GetRequiredService<AgentSettingsService>().GetAsync();
        // Guided Development settings row + local admin token (feature remains disabled by default).
        await scope.ServiceProvider.GetRequiredService<DevelopmentService>().GetSettingsAsync();
        developmentAdminTokens.GetOrCreateToken();
        Console.WriteLine($"database migrated: {dbPath}");
        return 0;
    }
    await scope.ServiceProvider.GetRequiredService<DevelopmentService>().GetSettingsAsync();
    developmentAdminTokens.GetOrCreateToken();
}

// Re-attach to any wrapper processes that outlived a previous router process before accepting
// requests, so the DB/UI reflect reality (not stale pre-restart state) from the first page load.
using (var scope = app.Services.CreateScope())
{
    var reconciliation = scope.ServiceProvider.GetRequiredService<LR.Application.Services.WrapperReconciliationService>();
    await reconciliation.ReconcileAsync();
}

// Servers on remote agents can't be checked until their agent connects (it re-attaches them
// then) — show them as reconnecting rather than with stale pre-restart state.
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
    var remoteUp = await context.ServerInstances
        .Where(s => s.AgentId != null && (s.Status == ServerStatus.Running || s.Status == ServerStatus.Starting))
        .ToListAsync();
    foreach (var server in remoteUp)
        server.Status = ServerStatus.Reconnecting;
    if (remoteUp.Count > 0)
        await context.SaveChangesAsync();
}

// Register existing preset model files into the model library so it's populated without a
// manual import step on upgrade.
using (var scope = app.Services.CreateScope())
{
    var modelReconciliation = scope.ServiceProvider.GetRequiredService<ModelLibraryReconciliationService>();
    await modelReconciliation.ReconcileAsync();
}

// Seed the built-in compile recipes and flag any managed build whose folder has gone missing.
using (var scope = app.Services.CreateScope())
{
    var engineReconciliation = scope.ServiceProvider.GetRequiredService<LR.Application.Services.EngineBuildReconciliationService>();
    await engineReconciliation.ReconcileAsync();
}

// When the routing API has its own port, keep the two surfaces strictly separated: the admin
// port never serves routing/protocol traffic, and the routing port serves nothing else (so
// exposing it externally doesn't also expose the dashboard, SignalR hubs, or stats API). This
// checks the actual TCP connection port rather than the Host header, which a client could spoof.
if (splitRoutingPort)
{
    app.Use(async (context, next) =>
    {
        var isRoutingPort = context.Connection.LocalPort == routingPort;
        var isRoutingPath = IsRoutingApiPath(context.Request.Path);

        if (isRoutingPath != isRoutingPort && context.Request.Path != "/health")
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next();
    });
}

// Naming a model of the wrong kind (a chat request for an image model, or the reverse) is the
// client's mistake — answer 400 with the reason rather than letting it surface as a 500.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (ModelModalityMismatchException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "invalid_request_error", code = "model_not_supported" } });
    }
    catch (ModelNotFoundException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "invalid_request_error", code = "model_not_found" } });
    }
    catch (ModelUnavailableException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "service_unavailable", code = "model_unavailable" } });
    }
    catch (MemoryBudgetExceededException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new
        {
            error = new { message = ex.Message, type = "service_unavailable", code = MemoryBudgetExceededException.Code }
        });
    }
    catch (QueueFullException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = "30";
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "rate_limit_error", code = "queue_full" } });
    }
    catch (QueueTimeoutException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "timeout_error", code = "queue_timeout" } });
    }
    catch (LR.Core.Services.Development.DevelopmentApiException ex) when (!context.Response.HasStarted && context.Request.Path.StartsWithSegments("/api/development"))
    {
        context.Response.StatusCode = ex.StatusCode;
        await context.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                code = ex.Code,
                message = ex.Message,
                details = ex.Details
            }
        });
    }
    catch (System.Text.Json.JsonException) when (!context.Response.HasStarted && context.Request.Path.StartsWithSegments("/api/development"))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = new { code = "invalid_json", message = "request body is not valid JSON" } });
    }
});

// Guided Development boundary: loopback-only local administration by default, Host/Origin checks.
app.UseDevelopmentBoundary();

app.UseStaticFiles();
app.UseWebSockets();
app.MapRazorPages();

// In-page router assistant (admin listener only; /api/assistant/* is intentionally NOT in
// IsRoutingApiPath so the split routing port never exposes it).
app.MapAssistantEndpoints();

// Agent enrollment, WebSocket, packages, model copies and install scripts
app.MapAgentEndpoints();
app.MapAgentHandoffEndpoints();

// SignalR hub for server lifecycle events
app.MapHub<LR.Application.Hubs.ServerHub>("/serverHub");

// SignalR hub for model download progress
app.MapHub<LR.Application.Hubs.ModelDownloadHub>("/modelDownloadHub");

// SignalR hub for live inference statistics
app.MapHub<LR.Application.Hubs.StatsHub>("/statsHub");

// --- Health endpoint for agents ---
app.MapGet("/health", async (IServerManager serverManager, ModelAvailabilityService availability,
    LRDbContext context, AgentConnectionManager connections, HttpContext http) =>
{
    var instances = (await serverManager.GetAllInstancesAsync()).ToList();
    var models = await availability.EnsureFreshAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3), http.RequestAborted);
    var agents = await context.RemoteAgents.AsNoTracking().ToListAsync(http.RequestAborted);
    var agentStates = agents.ToDictionary(a => a.Id, a => AgentUiState.From(a, connections.IsAgentOnline(a.Id)));
    bool NodeOnline(ServerInstance s) =>
        s.AgentId is not { } id || (agentStates.TryGetValue(id, out var state) && state.State == AgentAvailability.Online);

    // "idle" is the normal resting state (IdleUnloadMinutes stops unused engines), so the
    // status word must not call that unhealthy. A running-but-unhealthy server is an active
    // failure ("unhealthy"); an errored server is "degraded" while other servers can still
    // serve (or cold-start), and "unhealthy" only when nothing usable is left. An unavailable
    // model path or an offline/standby/moving node also degrades health while the rest of the
    // router remains usable.
    var running = instances.Any(s => NodeOnline(s) && s.Status == ServerStatus.Running && s.IsHealthy);
    var activeFailure = instances.Any(s => NodeOnline(s) && s.Status == ServerStatus.Running && !s.IsHealthy);
    var errored = instances.Any(s => NodeOnline(s) && s.Status == ServerStatus.Error);
    var usable = instances.Any(s => s.IsEnabled && NodeOnline(s)
                                    && s.Status != ServerStatus.Error
                                    && !(s.Status == ServerStatus.Running && !s.IsHealthy));
    var modelsUnavailable = models.PresetsUnavailable > 0 || models.LibraryModelsMissing > 0;
    var relevantNodes = agents.Where(a => a.IsEnabled
        && (a.LastSeenAt is not null || a.HandoffStartedAt is not null || a.HandoffCompletedAt is not null
            || instances.Any(s => s.AgentId == a.Id))).ToList();
    var nodesUnavailable = relevantNodes.Where(a => agentStates[a.Id].State != AgentAvailability.Online).ToList();
    var anyNodeMoving = relevantNodes.Any(a => agentStates[a.Id].State == AgentAvailability.Moving);

    string status;
    if (instances.Count == 0)
        status = "degraded";
    else if (activeFailure)
        status = "unhealthy";
    else if (errored)
        status = usable ? "degraded" : "unhealthy";
    else if (modelsUnavailable || anyNodeMoving || nodesUnavailable.Count > 0)
        status = "degraded";
    else if (running)
        status = "healthy";
    else
        status = "idle";

    return Results.Json(new
    {
        gateway = "up",
        status,
        ready = running,
        models = new
        {
            presetsAvailable = models.PresetsAvailable,
            presetsUnavailable = models.PresetsUnavailable,
            libraryMissing = models.LibraryModelsMissing,
            checkedAt = models.CheckedAt,
            unavailable = models.Unavailable.Select(m => new
            {
                m.Name,
                m.Server,
                m.Path,
                m.Reason
            })
        },
        nodes = agents.Select(a =>
        {
            var state = agentStates[a.Id];
            return new
            {
                id = a.Id,
                name = a.Name,
                enabled = a.IsEnabled,
                state = state.State.ToString().ToLowerInvariant(),
                label = state.Label,
                lastSeenAt = a.LastSeenAt,
                lastRemoteAddress = a.LastRemoteAddress,
                handoffTargetName = state.TargetName,
                handoffTargetUrl = state.TargetUrl,
                handoffSince = state.Since,
                handoffSummary = state.Summary,
                handoffNote = state.Note,
            };
        }),
        servers = instances.Select(s =>
        {
            var nodeState = s.AgentId is { } aid && agentStates.TryGetValue(aid, out var state)
                ? state.State.ToString().ToLowerInvariant()
                : "online";
            return new
            {
                s.Name,
                s.Status,
                healthy = s.IsHealthy,
                agentId = s.AgentId,
                nodeState,
            };
        })
    });
});

// Minimal Prometheus text endpoint for the home-lab healthcheck. Keep it on the dashboard
// listener; the hardening reverse proxy is expected to protect it with the UI.
app.MapGet("/metrics", async (
    IServerManager serverManager,
    IRequestQueueService queue,
    LRDbContext db,
    ILiveSpeedTracker liveSpeed,
    IStatisticsService statistics,
    RouterMetrics metrics,
    INodeTelemetryService telemetry,
    AgentConnectionManager connections) =>
{
    var instances = await serverManager.GetAllInstancesAsync();
    var presetCount = await db.ModelPresets.CountAsync();
    var speeds = liveSpeed.Snapshot();
    var text = new StringBuilder();
    text.AppendLine("# HELP lr_up Router process is up.");
    text.AppendLine("# TYPE lr_up gauge");
    text.AppendLine("lr_up 1");
    text.AppendLine("# HELP lr_queue_depth Requests waiting for a server slot.");
    text.AppendLine("# TYPE lr_queue_depth gauge");
    text.AppendLine($"lr_queue_depth {queue.PendingCount}");
    text.AppendLine("# HELP lr_presets_total Configured presets.");
    text.AppendLine("# TYPE lr_presets_total gauge");
    text.AppendLine($"lr_presets_total {presetCount}");
    text.AppendLine("# HELP lr_server_status Server status (0 idle, 1 starting, 2 running, 3 stopping, 4 error).");
    text.AppendLine("# TYPE lr_server_status gauge");
    foreach (var server in instances)
    {
        var name = server.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
        text.AppendLine($"lr_server_status{{name=\"{name}\"}} {(int)server.Status}");
        text.AppendLine($"lr_server_healthy{{name=\"{name}\"}} {(server.IsHealthy ? 1 : 0)}");
    }
    text.AppendLine("# HELP lr_prompt_tokens_per_second Prompt-processing tokens per second (live when known, otherwise last completed request).");
    text.AppendLine("# TYPE lr_prompt_tokens_per_second gauge");
    text.AppendLine("# HELP lr_generation_tokens_per_second Generated tokens per second (live when generating, otherwise last completed request).");
    text.AppendLine("# TYPE lr_generation_tokens_per_second gauge");
    text.AppendLine("# HELP lr_speed_phase Live throughput phase (0 idle, 1 prefilling, 2 generating).");
    text.AppendLine("# TYPE lr_speed_phase gauge");
    foreach (var server in instances)
    {
        if (!speeds.TryGetValue(server.Id, out var speed))
            continue;

        var name = server.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var prompt = speed.PromptTokensPerSecond ?? speed.LastPromptTokensPerSecond;
        var generation = speed.GenerationTokensPerSecond ?? speed.LastGenerationTokensPerSecond;
        if (prompt is { } pp)
            text.AppendLine($"lr_prompt_tokens_per_second{{server=\"{name}\"}} {pp.ToString("0.###", CultureInfo.InvariantCulture)}");
        if (generation is { } tg)
            text.AppendLine($"lr_generation_tokens_per_second{{server=\"{name}\"}} {tg.ToString("0.###", CultureInfo.InvariantCulture)}");
        text.AppendLine($"lr_speed_phase{{server=\"{name}\"}} {(int)speed.Phase}");
    }
    // Draft acceptance metrics: the latest completed request per preset (not live). Series are
    // emitted only when that request reported speculative-decoding counters; labels are bounded
    // to configured server/preset names and escaped as Prometheus label values.
    text.AppendLine("# HELP lr_draft_acceptance_ratio Draft acceptance ratio of the last completed request per server/preset (0..1, not live).");
    text.AppendLine("# TYPE lr_draft_acceptance_ratio gauge");
    text.AppendLine("# HELP lr_draft_mean_accepted_len Mean accepted draft sequence length of the last completed request per server/preset (not live).");
    text.AppendLine("# TYPE lr_draft_mean_accepted_len gauge");
    var presets = await db.ModelPresets.AsNoTracking()
        .Select(p => new { p.Id, p.Name, p.ServerInstanceId })
        .ToListAsync();
    if (presets.Count > 0)
    {
        var latestStats = await statistics.GetLatestByPresetAsync(presets.Select(p => p.Id).ToList());
        var serverNames = instances.ToDictionary(s => s.Id, s => s.Name);
        foreach (var preset in presets.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (!latestStats.TryGetValue(preset.Id, out var stat))
                continue;

            var serverId = stat.ServerInstanceId != Guid.Empty ? stat.ServerInstanceId : preset.ServerInstanceId;
            if (!serverNames.TryGetValue(serverId, out var serverName))
                continue;

            var serverLabel = EscapePrometheusLabel(serverName);
            var presetLabel = EscapePrometheusLabel(preset.Name);
            if (stat.DraftAcceptanceRate is { } ratio && double.IsFinite(ratio))
                text.AppendLine($"lr_draft_acceptance_ratio{{server=\"{serverLabel}\",preset=\"{presetLabel}\"}} {ratio.ToString("G7", CultureInfo.InvariantCulture)}");
            if (stat.DraftMeanLen is { } meanLen && double.IsFinite(meanLen))
                text.AppendLine($"lr_draft_mean_accepted_len{{server=\"{serverLabel}\",preset=\"{presetLabel}\"}} {meanLen.ToString("G7", CultureInfo.InvariantCulture)}");
        }
    }
    text.AppendLine("# HELP lr_process_working_set_bytes Router process working set.");
    text.AppendLine("# TYPE lr_process_working_set_bytes gauge");
    text.AppendLine($"lr_process_working_set_bytes {Environment.WorkingSet}");
    text.AppendLine("# HELP lr_uptime_seconds Router process uptime.");
    text.AppendLine("# TYPE lr_uptime_seconds gauge");
    text.AppendLine($"lr_uptime_seconds {Environment.TickCount64 / 1000}");

    // Bounded request/queue/cold-start/token counters and histograms.
    text.Append(metrics.Render());

    // Node power/thermal/RAM gauges from the latest telemetry sample per node.
    text.AppendLine("# HELP lr_node_online Remote node online state (1 online, 0 otherwise).");
    text.AppendLine("# TYPE lr_node_online gauge");
    text.AppendLine("# HELP lr_node_gpu_temperature_celsius Maximum GPU temperature in °C.");
    text.AppendLine("# TYPE lr_node_gpu_temperature_celsius gauge");
    text.AppendLine("# HELP lr_node_gpu_power_watts GPU power draw in watts.");
    text.AppendLine("# TYPE lr_node_gpu_power_watts gauge");
    text.AppendLine("# HELP lr_node_gpu_power_limit_watts Enforced GPU power limit in watts.");
    text.AppendLine("# TYPE lr_node_gpu_power_limit_watts gauge");
    text.AppendLine("# HELP lr_node_gpu_vram_used_bytes GPU memory used in bytes.");
    text.AppendLine("# TYPE lr_node_gpu_vram_used_bytes gauge");
    text.AppendLine("# HELP lr_node_gpu_vram_total_bytes GPU memory total in bytes.");
    text.AppendLine("# TYPE lr_node_gpu_vram_total_bytes gauge");
    text.AppendLine("# HELP lr_node_gpu_vram_free_bytes GPU memory free in bytes.");
    text.AppendLine("# TYPE lr_node_gpu_vram_free_bytes gauge");
    text.AppendLine("# HELP lr_node_cpu_temperature_celsius CPU temperature in °C.");
    text.AppendLine("# TYPE lr_node_cpu_temperature_celsius gauge");
    text.AppendLine("# HELP lr_node_cpu_package_watts CPU package power in watts.");
    text.AppendLine("# TYPE lr_node_cpu_package_watts gauge");
    text.AppendLine("# HELP lr_node_memory_used_bytes Host memory used in bytes.");
    text.AppendLine("# TYPE lr_node_memory_used_bytes gauge");
    text.AppendLine("# HELP lr_node_memory_total_bytes Host memory total in bytes.");
    text.AppendLine("# TYPE lr_node_memory_total_bytes gauge");
    text.AppendLine("# HELP lr_node_throttle_active GPU throttle reason active (1 active, 0 inactive).");
    text.AppendLine("# TYPE lr_node_throttle_active gauge");
    var knownThrottleReasons = new[]
    {
        "sw_power_cap", "sw_thermal_slowdown", "hw_thermal_slowdown", "hw_power_brake_slowdown",
    };
    var remoteAgents = await db.RemoteAgents.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
    foreach (var agent in remoteAgents)
    {
        var node = EscapeMetricLabel(agent.Name);
        text.AppendLine($"lr_node_online{{node=\"{node}\"}} {(connections.IsAgentOnline(agent.Id) ? 1 : 0)}");
        var latest = await telemetry.GetLatestAsync(agent.Id);
        if (latest is null)
            continue;

        void AppendGauge(string name, double? value)
        {
            if (value is { } v && double.IsFinite(v))
                text.AppendLine($"{name}{{node=\"{node}\"}} {v.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        AppendGauge("lr_node_gpu_temperature_celsius", latest.GpuTemperatureC);
        AppendGauge("lr_node_gpu_power_watts", latest.GpuPowerWatts);
        AppendGauge("lr_node_gpu_power_limit_watts", latest.GpuPowerLimitWatts);
        AppendGauge("lr_node_gpu_vram_used_bytes", latest.GpuMemoryUsedBytes);
        AppendGauge("lr_node_gpu_vram_total_bytes", latest.GpuMemoryTotalBytes);
        AppendGauge("lr_node_gpu_vram_free_bytes", latest.GpuMemoryFreeBytes);
        AppendGauge("lr_node_cpu_temperature_celsius", latest.CpuTemperatureC);
        AppendGauge("lr_node_cpu_package_watts", latest.CpuPackageWatts);
        AppendGauge("lr_node_memory_used_bytes", latest.MemoryUsedBytes);
        AppendGauge("lr_node_memory_total_bytes", latest.MemoryTotalBytes);

        var activeReasons = latest.GpuThrottleReasons?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var reason in knownThrottleReasons)
            text.AppendLine($"lr_node_throttle_active{{node=\"{node}\",reason=\"{reason}\"}} {(activeReasons.Contains(reason) ? 1 : 0)}");
    }

    // Measured/peak per-server VRAM and RSS reported by agents.
    text.AppendLine("# HELP lr_server_vram_bytes Measured per-server VRAM in bytes.");
    text.AppendLine("# TYPE lr_server_vram_bytes gauge");
    text.AppendLine("# HELP lr_server_rss_bytes Measured per-server host RSS in bytes.");
    text.AppendLine("# TYPE lr_server_rss_bytes gauge");
    text.AppendLine("# HELP lr_server_vram_peak_bytes Peak measured per-server VRAM in bytes.");
    text.AppendLine("# TYPE lr_server_vram_peak_bytes gauge");
    text.AppendLine("# HELP lr_server_rss_peak_bytes Peak measured per-server host RSS in bytes.");
    text.AppendLine("# TYPE lr_server_rss_peak_bytes gauge");
    var memoryRows = await db.ServerMemoryStats.AsNoTracking()
        .Join(db.ServerInstances.AsNoTracking(), m => m.ServerInstanceId, s => s.Id, (m, s) => new
        {
            s.Name,
            m.MeasuredVramBytes,
            m.PeakVramBytes,
            m.MeasuredRssBytes,
            m.PeakRssBytes,
        })
        .ToListAsync();
    foreach (var row in memoryRows)
    {
        var server = EscapeMetricLabel(row.Name);
        if (row.MeasuredVramBytes is { } vram)
            text.AppendLine($"lr_server_vram_bytes{{server=\"{server}\"}} {vram}");
        if (row.MeasuredRssBytes is { } rss)
            text.AppendLine($"lr_server_rss_bytes{{server=\"{server}\"}} {rss}");
        if (row.PeakVramBytes is { } peakVram)
            text.AppendLine($"lr_server_vram_peak_bytes{{server=\"{server}\"}} {peakVram}");
        if (row.PeakRssBytes is { } peakRss)
            text.AppendLine($"lr_server_rss_peak_bytes{{server=\"{server}\"}} {peakRss}");
    }

    return Results.Text(text.ToString(), "text/plain; version=0.0.4");
});

// Playground (dashboard chat + benchmark history) — admin-only, independent of EnabledProtocols
app.MapPlaygroundEndpoints();

// Benchmark registry API (profiles/cases/evaluations/ratings/artifacts) — admin-only
app.MapBenchmarkEndpoints();

// Guided Development control API (authenticated local admin + scoped bridge credentials)
app.MapDevelopmentEndpoints();
app.MapDevelopmentTargetEndpoints();
app.MapDevelopmentUsageEndpoints();

// Map stats API endpoints (Razor Pages return JSON via JsonResult)
// These are accessible at /api/stats/* routes

// --- Protocol API Endpoints ---
var enabledProtocols = gatewaySettings.EnabledProtocols.Length > 0
    ? new HashSet<ApiProtocol>(gatewaySettings.EnabledProtocols)
    : new HashSet<ApiProtocol> { ApiProtocol.OpenAI, ApiProtocol.Claude, ApiProtocol.Ollama };

if (enabledProtocols.Contains(ApiProtocol.OpenAI))
{
    app.MapOpenAiEndpoints();
    app.MapResponsesEndpoints();
}

if (enabledProtocols.Contains(ApiProtocol.Claude))
{
    app.MapClaudeEndpoints();
}

if (enabledProtocols.Contains(ApiProtocol.Ollama))
{
    app.MapOllamaEndpoints();
}

app.Run();
return 0;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void AddEventLogging(ILoggingBuilder logging)
{
    var settings = new Microsoft.Extensions.Logging.EventLog.EventLogSettings { SourceName = "LLM Router" };
    logging.AddEventLog(settings);
}

static string EscapePrometheusLabel(string value) =>
    value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");

// Matches the protocol-compatible routing endpoints mapped in LR.Application.Pages.Api
// (OpenAI/Claude/Responses under /v1/*, Ollama under /api/*) — everything else (Razor pages,
// SignalR hubs, static assets, the /api/stats/* dashboard data endpoints) is "admin" traffic.
static string EscapeMetricLabel(string value) =>
    value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

static bool IsRoutingApiPath(PathString path) =>
    path.StartsWithSegments("/v1") ||
    path.StartsWithSegments("/api/version") ||
    path.StartsWithSegments("/api/chat") ||
    path.StartsWithSegments("/api/tags") ||
    path.StartsWithSegments("/api/show") ||
    path.StartsWithSegments("/api/generate") ||
    path.StartsWithSegments("/api/embed") ||
    path.StartsWithSegments("/api/embeddings") ||
    path.StartsWithSegments("/api/ps");
