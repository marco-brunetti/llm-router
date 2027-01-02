using System.Diagnostics;
using System.Net.WebSockets;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Pages.Api;

/// <summary>
/// <c>GET /v1/realtime</c> WebSocket reverse proxy to llama.cpp's native realtime voice endpoint
/// (OpenAI Realtime-style events; e.g. LFM3-Omni). It follows the same gateway contract as the
/// other OpenAI routes: API-key scoping, model resolution, routing (cold start, queue, replica
/// priority, memory-group eviction, fallback), a concurrency lease held for the whole session,
/// and metadata-only request logging. The client is upgraded only after the backend WebSocket
/// handshake succeeds, so pre-upgrade rejections are normal HTTP errors (400/403/404/429/503/504).
/// Frames are pumped verbatim in both directions (text and binary) and never logged.
/// </summary>
public class RealtimeGateway
{
    public const string Path = "/v1/realtime";

    private readonly ILogger<RealtimeGateway> _logger;
    private readonly IServerManager _serverManager;
    private readonly IPresetManager _presetManager;
    private readonly IRoutingEngine _routingEngine;
    private readonly IRequestQueueService _queue;
    private readonly IApiRequestLogger _requestLogger;
    private readonly GatewaySettings _gatewaySettings;
    private readonly IApiKeyRequestContext _apiKeyContext;
    private readonly IApiKeyUsageService _usage;

    public RealtimeGateway(
        ILogger<RealtimeGateway> logger,
        IServerManager serverManager,
        IPresetManager presetManager,
        IRoutingEngine routingEngine,
        IRequestQueueService queue,
        IApiRequestLogger requestLogger,
        GatewaySettings gatewaySettings,
        IApiKeyRequestContext apiKeyContext,
        IApiKeyUsageService usage)
    {
        _logger = logger;
        _serverManager = serverManager;
        _presetManager = presetManager;
        _routingEngine = routingEngine;
        _queue = queue;
        _requestLogger = requestLogger;
        _gatewaySettings = gatewaySettings;
        _apiKeyContext = apiKeyContext;
        _usage = usage;
    }

    /// <summary>
    /// Handles a WebSocket upgrade request. Writes HTTP JSON errors before the upgrade; after the
    /// upgrade the response is owned by the WebSocket.
    /// </summary>
    public async Task HandleAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await WriteErrorAsync(http, 400,
                $"GET {Path} is a WebSocket endpoint. Upgrade with ?model=<model> and the Authorization/x-api-key header when API keys are enabled.",
                null, cancellationToken);
            return;
        }

        if (!IsOriginAllowed(http.Request.Headers.Origin.ToString(), http.Request.Host.Host, _gatewaySettings.RealtimeAllowedOrigins))
        {
            await WriteErrorAsync(http, 403, "WebSocket origin is not allowed.", "origin_not_allowed", cancellationToken);
            return;
        }

        var model = ResolveModelName(http.Request.Query["model"].FirstOrDefault(), http.Request.Headers["x-model"].FirstOrDefault());
        if (string.IsNullOrWhiteSpace(model))
        {
            await WriteErrorAsync(http, 400, "Missing 'model' query parameter (or X-Model header) for /v1/realtime.", "model_required", cancellationToken);
            return;
        }

        var candidates = _presetManager.FindAllByModelName(model);
        if (candidates.Count == 0)
        {
            await WriteErrorAsync(http, 404, $"Model '{model}' not found.", "model_not_found", cancellationToken);
            return;
        }

        var allowed = candidates.Where(p => _apiKeyContext.IsModelAllowed(p.Id)).ToList();
        if (allowed.Count == 0)
        {
            await WriteErrorAsync(http, 403, $"Model '{model}' is not accessible with this API key.", null, cancellationToken);
            return;
        }

        var supported = allowed.Where(CanServePreset).ToList();
        if (supported.Count == 0)
        {
            await WriteErrorAsync(http, 400,
                $"Model '{model}' cannot serve {Path}. It must be a llama.cpp preset whose model supports audio/realtime (or has Realtime voice explicitly enabled).",
                "realtime_unsupported", cancellationToken);
            return;
        }

        var preferred = supported[0];
        var subProtocols = ParseSubProtocols(http.Request.Headers["Sec-WebSocket-Protocol"].ToString());
        var extraQuery = http.Request.Query
            .SelectMany(kv => kv.Value.Select(v => new KeyValuePair<string, string?>(kv.Key, v)))
            .ToList();

        var routeRequest = new RouteRequest
        {
            ModelName = model,
            PresetId = preferred.Id,
            ApiKeyId = _apiKeyContext.CurrentKey?.Id,
            Modality = EngineModality.Text,
            Payload = DescribeHandshake(model, subProtocols),
            BackendEndpoint = Path,
        };

        var sw = Stopwatch.StartNew();
        Guid logId = Guid.Empty;
        try { logId = await _requestLogger.LogIncomingAsync(ApiProtocol.OpenAI, Path, routeRequest.Payload, model); }
        catch { /* Logging failure shouldn't block the request */ }

        ServerInstance? server = null;
        ModelPreset? preset = null;
        RouteDecision? decision = null;
        WebSocket? backendSocket = null;
        var wasQueued = false;
        try
        {
            decision = await RouteDecisionResolver.ResolveAsync(_routingEngine, _queue, routeRequest, cancellationToken);
            server = decision.Server;
            wasQueued = decision.Queued;
            var actualPresetId = server.ActivePresetId ?? routeRequest.PresetId ?? preferred.Id;
            preset = _presetManager.GetById(actualPresetId) ?? preferred;

            var provider = _serverManager.GetProvider(server.Id)
                ?? throw new InvalidOperationException($"No backend provider registered for instance {server.Name}");
            if (provider is not IRealtimeBackendProvider realtimeProvider)
                throw new RealtimeUnsupportedException($"{server.Name} does not support realtime WebSocket connections.");

            var props = (provider as IServerCapacityProvider)?.ServerProps;
            if (!RealtimeCapability.CanServe(preset, server, props))
                throw new RealtimeUnsupportedException(
                    $"Model '{preset.Name}' on {server.Name} does not report audio/realtime support. " +
                    $"Enable the preset's Realtime voice setting ({RealtimeCapability.PresetSetting}) or use an audio model.");

            var servedModel = string.IsNullOrWhiteSpace(preset.ModelAlias) ? preset.Name : preset.ModelAlias!;
            var backendQuery = BuildBackendQuery(extraQuery, servedModel);

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (_gatewaySettings.RealtimeConnectTimeoutSeconds > 0)
                    connectCts.CancelAfter(TimeSpan.FromSeconds(_gatewaySettings.RealtimeConnectTimeoutSeconds));
                backendSocket = await realtimeProvider.ConnectRealtimeAsync(preset, backendQuery, subProtocols, connectCts.Token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            decision?.Dispose();
            backendSocket?.Dispose();
            await HandlePreUpgradeFailureAsync(http, logId, model, ex, cancellationToken);
            return;
        }
        catch
        {
            decision?.Dispose();
            backendSocket?.Dispose();
            throw;
        }

        // Both sockets are ready: upgrade the client and pump frames until either side closes or a
        // limit/cancellation ends the session. The routing lease spans the whole session.
        using (decision)
        {
            WebSocket clientSocket;
            try
            {
                // Mirror the backend's negotiated subprotocol; if it doesn't negotiate one
                // (llama.cpp ignores the header) select the client's first offer so browser
                // Realtime clients that require an echoed subprotocol still complete the upgrade.
                var acceptedSubProtocol = !string.IsNullOrEmpty(backendSocket!.SubProtocol)
                    ? backendSocket.SubProtocol
                    : subProtocols.FirstOrDefault();
                var acceptContext = new WebSocketAcceptContext
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(20),
                };
                if (!string.IsNullOrEmpty(acceptedSubProtocol))
                    acceptContext.SubProtocol = acceptedSubProtocol;
                clientSocket = await http.WebSockets.AcceptWebSocketAsync(acceptContext);
            }
            catch (Exception ex)
            {
                backendSocket?.Dispose();
                _logger.LogWarning(ex, "Realtime WebSocket upgrade failed for model {Model}", model);
                if (logId != Guid.Empty)
                {
                    try { await _requestLogger.LogErrorAsync(logId, "WebSocket upgrade failed.", 500); } catch { }
                }
                return;
            }

            using (clientSocket)
            using (backendSocket)
            {
                var options = new RealtimeProxyOptions
                {
                    IdleTimeout = _gatewaySettings.RealtimeIdleTimeoutSeconds > 0
                        ? TimeSpan.FromSeconds(_gatewaySettings.RealtimeIdleTimeoutSeconds)
                        : null,
                    MaxDuration = _gatewaySettings.RealtimeMaxSessionSeconds > 0
                        ? TimeSpan.FromSeconds(_gatewaySettings.RealtimeMaxSessionSeconds)
                        : null,
                };

                RealtimeSessionStats stats;
                try
                {
                    stats = await RealtimeProxy.PumpAsync(clientSocket, backendSocket!, options, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Realtime session ended with an error for model {Model}", model);
                    stats = new RealtimeSessionStats(0, 0, 0, 0, 0, 0, null, null, null, false, false, false, cancellationToken.IsCancellationRequested);
                }

                sw.Stop();
                var summary = SummarizeSession(stats, sw.Elapsed);
                _logger.LogInformation("Realtime {Model} on {Server}: {Summary}", preset?.Name ?? model, server?.Name, summary);
                if (logId != Guid.Empty)
                {
                    try
                    {
                        await _requestLogger.LogCompletionAsync(logId, server, preset,
                            new RouteResponse { TotalLatencyMs = sw.Elapsed.TotalMilliseconds }, 200, summary, true, wasQueued);
                    }
                    catch { /* Logging failure shouldn't block completion */ }
                }
                try
                {
                    await _usage.RecordAsync(routeRequest.ApiKeyId, preset?.Name ?? model, preset?.Id ?? preferred.Id, 0, 0);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to record API key usage for realtime session"); }
            }
        }
    }

    /// <summary>
    /// The model a client is asking for: <c>?model=</c> query (the OpenAI Realtime convention)
    /// or the <c>X-Model</c> header (useful for clients that build the URL before the model name).
    /// </summary>
    public static string? ResolveModelName(string? queryModel, string? headerModel)
    {
        if (!string.IsNullOrWhiteSpace(queryModel)) return queryModel.Trim();
        if (!string.IsNullOrWhiteSpace(headerModel)) return headerModel.Trim();
        return null;
    }

    /// <summary>
    /// Builds the query sent to llama.cpp's <c>/v1/realtime</c>: the served model name plus any
    /// remaining client query parameters (e.g. <c>intent=transcription</c>), dropping gateway/API
    /// credentials so a client key never reaches the backend URL.
    /// </summary>
    public static string BuildBackendQuery(IEnumerable<KeyValuePair<string, string?>> clientQuery, string model)
    {
        var parts = new List<string> { "model=" + Uri.EscapeDataString(model) };
        foreach (var (key, value) in clientQuery)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (key.Equals("model", StringComparison.OrdinalIgnoreCase)
                || key.Equals("api_key", StringComparison.OrdinalIgnoreCase)
                || key.Equals("access_token", StringComparison.OrdinalIgnoreCase))
                continue;
            parts.Add(value is null
                ? Uri.EscapeDataString(key)
                : Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(value));
        }
        return "?" + string.Join("&", parts);
    }

    /// <summary>Parses a comma-separated <c>Sec-WebSocket-Protocol</c> header into distinct tokens.</summary>
    public static IReadOnlyList<string> ParseSubProtocols(string? header) =>
        string.IsNullOrWhiteSpace(header)
            ? []
            : header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Browser WebSocket origin validation: native clients send no Origin and are allowed;
    /// same-host and loopback origins are allowed; other origins must be listed explicitly in
    /// <see cref="GatewaySettings.RealtimeAllowedOrigins"/>. This prevents a page on another site
    /// from opening a voice session against the router with the user's browser context.
    /// </summary>
    public static bool IsOriginAllowed(string? origin, string? requestHost, IEnumerable<string>? allowedOrigins = null)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return true;
        origin = origin.Trim();

        if (allowedOrigins is not null
            && allowedOrigins.Any(o => !string.IsNullOrWhiteSpace(o) && string.Equals(o.Trim(), origin, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            || (originUri.Scheme != Uri.UriSchemeHttp && originUri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(originUri.Host))
            return false;
        if (originUri.IsLoopback)
            return true;

        var host = ExtractHost(requestHost);
        return host is not null && string.Equals(originUri.Host, host, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractHost(string? hostHeaderOrHost)
    {
        if (string.IsNullOrWhiteSpace(hostHeaderOrHost)) return null;
        var trimmed = hostHeaderOrHost.Trim();
        if (Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host;
        return trimmed.Trim('[', ']');
    }

    private bool CanServePreset(ModelPreset preset)
    {
        var owner = _serverManager.GetAllInstances().FirstOrDefault(s => s.Id == preset.ServerInstanceId);
        if (owner is null || !RealtimeCapability.IsSupportedEngine(owner.Engine))
            return false;
        var props = (_serverManager.GetProvider(owner.Id) as IServerCapacityProvider)?.ServerProps;
        return RealtimeCapability.CanServe(preset, owner, props);
    }

    private static string DescribeHandshake(string model, IReadOnlyList<string> subProtocols) =>
        $"[websocket realtime; model={model}; subprotocols={(subProtocols.Count == 0 ? "none" : string.Join(",", subProtocols))}]";

    private static string SummarizeSession(RealtimeSessionStats stats, TimeSpan elapsed)
    {
        var outcome = stats.MessageTooLarge ? "message-too-large"
            : stats.MaxDurationExceeded ? "max-duration"
            : stats.IdleTimeoutExceeded ? "idle-timeout"
            : stats.ClientAborted ? "client-aborted"
            : "closed";
        var close = stats.ClientCloseStatus ?? stats.BackendCloseStatus;
        return $"Realtime: {stats.ClientToBackendMessages} in ({stats.ClientToBackendBinaryMessages} binary, {stats.ClientToBackendBytes} B), " +
               $"{stats.BackendToClientMessages} out ({stats.BackendToClientBinaryMessages} binary, {stats.BackendToClientBytes} B), " +
               $"{elapsed.TotalSeconds:F1}s, {outcome}{(close is { } c ? $", close={c}" : "")}";
    }

    private async Task HandlePreUpgradeFailureAsync(HttpContext http, Guid logId, string model, Exception ex, CancellationToken cancellationToken)
    {
        var (status, message, code) = ex switch
        {
            RealtimeUnsupportedException e => (400, e.Message, "realtime_unsupported"),
            ModelNotFoundException => (404, ex.Message, "model_not_found"),
            ModelModalityMismatchException => (400, ex.Message, "model_not_supported"),
            ModelUnavailableException => (503, ex.Message, "model_unavailable"),
            QueueFullException => (429, ex.Message, "queue_full"),
            QueueTimeoutException => (504, ex.Message, "queue_timeout"),
            TimeoutException => (504, "Timed out waiting for the realtime backend.", "timeout"),
            OperationCanceledException => (504, "Timed out connecting to the realtime backend.", "timeout"),
            ArgumentException => (400, ex.Message, "invalid_request"),
            HttpRequestException => (502, BackendErrorClassifier.ToClientMessage(ex), "backend_unavailable"),
            _ => (502, BackendErrorClassifier.ToClientMessage(ex), "backend_unavailable"),
        };
        _logger.LogWarning(ex, "Realtime request failed for model {Model}", model);
        if (logId != Guid.Empty)
        {
            try { await _requestLogger.LogErrorAsync(logId, message, status); } catch { }
        }
        await WriteErrorAsync(http, status, message, code, cancellationToken);
    }

    private static async Task WriteErrorAsync(HttpContext http, int status, string message, string? code, CancellationToken cancellationToken)
    {
        if (http.Response.HasStarted)
            return;
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json; charset=utf-8";
        var body = new
        {
            error = new
            {
                message,
                type = status == 404 ? "not_found_error" : status >= 500 ? "server_error" : "invalid_request_error",
                code,
            },
        };
        try
        {
            await http.Response.WriteAsJsonAsync(body, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The client disconnected before the error could be written.
        }
    }

    private sealed class RealtimeUnsupportedException(string message) : Exception(message);
}
