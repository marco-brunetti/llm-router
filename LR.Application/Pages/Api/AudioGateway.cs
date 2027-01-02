using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Providers.AudioCpp;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;

namespace LR.Application.Pages.Api;

/// <summary>
/// Audio gateway endpoints backed by audio.cpp presets: OpenAI-style speech and transcription
/// plus the native generic task routes. Only presets on audio engines
/// (<see cref="EngineModality.Audio"/>) qualify.
/// </summary>
public class AudioGateway
{
    public const string SpeechPath = "/v1/audio/speech";
    public const string TranscriptionsPath = "/v1/audio/transcriptions";
    public const string TranscriptionsDetailsPath = "/v1/audio/transcriptions/details";
    public const string TasksRunPath = "/v1/audio/tasks/run";
    public const string TasksStreamPath = "/v1/audio/tasks/stream";
    public const string TasksBatchPath = "/v1/audio/tasks/batch";
    public const string VoicesPath = "/v1/audio/voices";

    private readonly ILogger<AudioGateway> _logger;
    private readonly IServerManager _serverManager;
    private readonly IPresetManager _presetManager;
    private readonly IRoutingEngine _routingEngine;
    private readonly IRequestQueueService _queue;
    private readonly IApiRequestLogger _requestLogger;
    private readonly GatewaySettings _gatewaySettings;
    private readonly IApiKeyRequestContext _apiKeyContext;
    private readonly IEngineCatalog _engines;
    private readonly IApiKeyUsageService _usage;

    public AudioGateway(
        ILogger<AudioGateway> logger,
        IServerManager serverManager,
        IPresetManager presetManager,
        IRoutingEngine routingEngine,
        IRequestQueueService queue,
        IApiRequestLogger requestLogger,
        GatewaySettings gatewaySettings,
        IApiKeyRequestContext apiKeyContext,
        IEngineCatalog engines,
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
        _engines = engines;
        _usage = usage;
    }

    public async Task<IResult> HandleSpeechAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return Error(400, "Missing request body.");
        return await ForwardJsonAsync(request.HttpContext, SpeechPath, SpeechPath, body, requestBodyMayBeStreaming: true, cancellationToken);
    }

    public Task<IResult> HandleTranscriptionAsync(HttpRequest request, CancellationToken cancellationToken) =>
        HandleTranscriptionCoreAsync(request, TranscriptionsPath, cancellationToken);

    public Task<IResult> HandleTranscriptionDetailsAsync(HttpRequest request, CancellationToken cancellationToken) =>
        HandleTranscriptionCoreAsync(request, TranscriptionsDetailsPath, cancellationToken);

    private async Task<IResult> HandleTranscriptionCoreAsync(HttpRequest request, string endpoint, CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
            {
                return Error(400, $"Invalid multipart form: {ex.Message}");
            }

            var model = form["model"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(model))
                return Error(400, "Missing 'model' in multipart form.");

            return await ForwardMultipartAsync(request.HttpContext, endpoint, endpoint, form, model, cancellationToken);
        }

        var body = await ReadBodyAsync(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return Error(400, "Missing request body.");
        return await ForwardJsonAsync(request.HttpContext, endpoint, endpoint, body, requestBodyMayBeStreaming: false, cancellationToken);
    }

    public async Task<IResult> HandleTasksRunAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return Error(400, "Missing request body.");
        return await ForwardJsonAsync(request.HttpContext, TasksRunPath, "/v1/tasks/run", body, requestBodyMayBeStreaming: false, cancellationToken);
    }

    public async Task<IResult> HandleTasksStreamAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return Error(400, "Missing request body.");
        return await ForwardJsonAsync(request.HttpContext, TasksStreamPath, "/v1/tasks/stream", body, requestBodyMayBeStreaming: true, cancellationToken);
    }

    public async Task<IResult> HandleTasksBatchAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return Error(400, "Missing request body.");
        return await ForwardJsonAsync(request.HttpContext, TasksBatchPath, "/v1/tasks/batch", body, false, cancellationToken);
    }

    public async Task<IResult> HandleVoicesAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var model = request.Query["model"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(model))
            return Error(400, "Missing 'model' query parameter.");
        return await ForwardJsonAsync(request.HttpContext, VoicesPath + "?model=" + Uri.EscapeDataString(model), $"/v1/audio/voices?model={Uri.EscapeDataString(model)}",
            "{}", requestBodyMayBeStreaming: false, cancellationToken, isGet: true, modelOverride: model);
    }

    private async Task<IResult> ForwardJsonAsync(
        HttpContext http, string publicPath, string backendPath, string body, bool requestBodyMayBeStreaming, CancellationToken cancellationToken,
        bool isGet = false, string? modelOverride = null)
    {
        string? model = modelOverride;
        JsonObject? parsedRoot = null;
        if (model is null)
        {
            try
            {
                if (JsonNode.Parse(body) is not JsonObject root || root["model"] is not JsonValue mv || !mv.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
                    return Error(400, "Missing 'model' in request body.");
                model = name;
                parsedRoot = root;
            }
            catch (JsonException)
            {
                return Error(400, "Invalid JSON in request body.");
            }
        }

        var (preset, error) = ResolveAudioPreset(model);
        if (error is not null) return error;

        var sfx = string.Equals(publicPath, TasksRunPath, StringComparison.Ordinal)
            ? AudioPresetSettings.SfxSettingsOf(preset!)
            : null;
        AudioSfxWindow? sfxWindow = null;
        var outboundBody = body;
        if (sfx is not null && parsedRoot is not null)
        {
            try
            {
                var requestObj = parsedRoot["request"] as JsonObject ?? parsedRoot;
                sfxWindow = AudioSfxPostProcessor.ApplyWindow(requestObj, sfx);
                outboundBody = parsedRoot.ToJsonString();
                _logger.LogInformation(
                    "SFX window for {Model}: requested {Requested}s, sending {Window}s",
                    model, sfxWindow.Value.RequestedSec, sfxWindow.Value.WindowSec);
            }
            catch (InvalidOperationException ex)
            {
                return Error(400, ex.Message);
            }
        }

        var routeRequest = new RouteRequest
        {
            ModelName = model,
            PresetId = preset!.Id,
            ApiKeyId = _apiKeyContext.CurrentKey?.Id,
            Modality = EngineModality.Audio,
            Payload = body,
            BackendEndpoint = backendPath,
        };

        var sw = Stopwatch.StartNew();
        Guid logId = Guid.Empty;
        try
        {
            var loggedIncoming = requestBodyMayBeStreaming || publicPath.Contains("tasks", StringComparison.OrdinalIgnoreCase)
                ? SummarizeJson(body)
                : LargeValueRedactor.Redact(body);
            logId = await _requestLogger.LogIncomingAsync(ApiProtocol.OpenAI, publicPath, loggedIncoming, model);
        }
        catch { /* logging failure shouldn't block */ }

        using var backendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = BackendTimeoutPolicy.Resolve(_gatewaySettings.BackendTimeoutSeconds, [preset]);
        if (timeout > 0) backendCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        ServerInstance? server = null;
        var wasQueued = false;
        double? queueWaitMs = null;
        try
        {
            using var decision = await RouteDecisionResolver.ResolveAsync(_routingEngine, _queue, routeRequest, cancellationToken);
            server = decision.Server;
            wasQueued = decision.Queued;
            queueWaitMs = decision.Queued ? decision.QueueWaitMs : null;
            if (_serverManager.GetProvider(server.Id) is not AudioCppProvider provider)
                throw new InvalidOperationException($"{server.Name} is not an audio.cpp server.");

            var retrySeeds = sfx is not null && sfxWindow is { } seedWin
                ? AudioSfxPostProcessor.RetrySeedsFor(seedWin.Seed, sfx)
                : Array.Empty<long>();
            var currentSeed = sfxWindow?.Seed ?? 0;

            for (var attempt = 0; ; attempt++)
            {
                if (attempt > 0 && parsedRoot is not null)
                {
                    var reqObj = parsedRoot["request"] as JsonObject ?? parsedRoot;
                    var retrySeed = retrySeeds[attempt - 1];
                    AudioSfxPostProcessor.SetSeed(reqObj, retrySeed);
                    currentSeed = retrySeed;
                    outboundBody = parsedRoot.ToJsonString();
                    _logger.LogInformation("SFX retry for {Model}: attempt {Attempt}, seed {Seed}",
                        model, attempt + 1, retrySeed);
                }

                var response = await provider.SendBackendAsync(
                    isGet ? HttpMethod.Get : HttpMethod.Post,
                    backendPath,
                    isGet ? null : new StringContent(AudioCppProvider.RewriteJsonModel(outboundBody), Encoding.UTF8, "application/json"),
                    HttpCompletionOption.ResponseHeadersRead,
                    backendCts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(backendCts.Token);
                    response.Dispose();
                    var message = AudioCppProvider.AudioError(errorBody) ?? $"audio.cpp returned {(int)response.StatusCode}.";
                    if (logId != Guid.Empty)
                    {
                        try { await _requestLogger.LogErrorAsync(logId, message, (int)response.StatusCode); } catch { }
                    }
                    return Error((int)response.StatusCode is >= 400 and < 600 ? (int)response.StatusCode : 502, message);
                }

                if (sfx is not null && sfxWindow is { } win && parsedRoot is not null)
                {
                    var rawBody = await response.Content.ReadAsStringAsync(backendCts.Token);
                    var statusCode = response.StatusCode;
                    var contentType = response.Content.Headers.ContentType?.ToString();
                    var passthroughHeaders = response.Headers
                        .Where(h => h.Key.StartsWith("X-AudioCPP-", StringComparison.OrdinalIgnoreCase) ||
                                    h.Key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(h => h.Key, h => h.Value.ToArray());
                    response.Dispose();

                    var responseBody = rawBody;
                    JsonNode? parsedResponse = null;
                    try { parsedResponse = JsonNode.Parse(rawBody); }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex, "SFX trim for {Model}: backend returned non-JSON audio response; passing it through unchanged", model);
                    }
                    if (parsedResponse is JsonObject resultRoot)
                    {
                        var target = resultRoot["result"] is JsonObject inner ? inner : resultRoot;
                        var trim = AudioSfxPostProcessor.TrimResult(target, sfx, win.RequestedSec, win.WindowSec);
                        if (trim.Status == AudioSfxTrimStatus.Silent && attempt < retrySeeds.Count)
                        {
                            _logger.LogWarning(
                                "SFX trim for {Model}: silent at seed {Seed} ({Detail}); retrying with seed {RetrySeed}",
                                model, currentSeed, trim.Message ?? "silence", retrySeeds[attempt]);
                            continue;
                        }
                        if (trim.Status == AudioSfxTrimStatus.Silent)
                        {
                            var message = $"The model returned only silence after {retrySeeds.Count + 1} attempt(s). Try another seed or a shorter description.";
                            _logger.LogWarning("SFX trim for {Model}: {Detail}", model, trim.Message ?? message);
                            if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, message, 502); } catch { } }
                            return Error(502, message);
                        }
                        if (trim.Status == AudioSfxTrimStatus.Trimmed)
                        {
                            _logger.LogInformation(
                                "SFX trim for {Model}: onset {OnsetMs:F1}ms, peak {Peak}, {OutputFrames} frames @ {SampleRate}Hz",
                                model, trim.Info?.OnsetMs ?? 0, trim.Info?.Peak ?? 0,
                                trim.Info?.OutputFrames ?? 0, trim.Info?.SampleRate ?? 0);
                            responseBody = resultRoot.ToJsonString();
                        }
                        else
                        {
                            _logger.LogWarning("SFX trim for {Model} skipped ({Status}): {Detail}",
                                model, trim.Status, trim.Message ?? "no detail");
                        }
                    }

                    if (logId != Guid.Empty)
                    {
                        try { await _requestLogger.LogCompletionAsync(logId, server, preset, new RouteResponse { TotalLatencyMs = sw.Elapsed.TotalMilliseconds }, 200, "audio.cpp response", requestBodyMayBeStreaming, wasQueued, queueWaitMs); } catch { }
                    }
                    try { await _usage.RecordAsync(routeRequest.ApiKeyId, preset.Name, preset.Id, 0, 0); } catch { }

                    http.Response.StatusCode = (int)statusCode;
                    foreach (var (key, values) in passthroughHeaders)
                        http.Response.Headers[key] = values;
                    if (!string.IsNullOrWhiteSpace(contentType))
                        http.Response.ContentType = contentType;
                    else
                        http.Response.ContentType = "application/json; charset=utf-8";
                    http.Response.Headers.CacheControl = "no-cache";
                    var bytes = Encoding.UTF8.GetBytes(responseBody);
                    http.Response.ContentLength = bytes.Length;
                    await http.Response.Body.WriteAsync(bytes, backendCts.Token);
                    return Results.Empty;
                }

                if (logId != Guid.Empty)
                {
                    try { await _requestLogger.LogCompletionAsync(logId, server, preset, new RouteResponse { TotalLatencyMs = sw.Elapsed.TotalMilliseconds }, 200, "audio.cpp response", requestBodyMayBeStreaming, wasQueued, queueWaitMs); } catch { }
                }
                try { await _usage.RecordAsync(routeRequest.ApiKeyId, preset.Name, preset.Id, 0, 0); } catch { }

                await CopyResponseAsync(response, http.Response, backendCts.Token);
                response.Dispose();
                return Results.Empty;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var status = ex switch
            {
                ModelNotFoundException => 404,
                ModelModalityMismatchException => 400,
                ModelUnavailableException => 503,
                TimeoutException or OperationCanceledException => 504,
                HttpRequestException { StatusCode: { } code } when (int)code is >= 400 and < 500 => (int)code,
                _ => 502,
            };
            var message = BackendErrorClassifier.ToClientMessage(ex);
            _logger.LogWarning(ex, "Audio request failed for {Model}", model);
            if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, message, status); } catch { } }
            return Error(status, message);
        }
    }

    private async Task<IResult> ForwardMultipartAsync(HttpContext http, string publicPath, string backendPath, IFormCollection form, string model, CancellationToken cancellationToken)
    {
        var (preset, error) = ResolveAudioPreset(model);
        if (error is not null) return error;

        var routeRequest = new RouteRequest
        {
            ModelName = model,
            PresetId = preset!.Id,
            ApiKeyId = _apiKeyContext.CurrentKey?.Id,
            Modality = EngineModality.Audio,
            Payload = $"[multipart form; files={form.Files.Count}; fields={string.Join(',', form.Keys)}]",
            BackendEndpoint = backendPath,
        };

        var sw = Stopwatch.StartNew();
        Guid logId = Guid.Empty;
        try
        {
            logId = await _requestLogger.LogIncomingAsync(ApiProtocol.OpenAI, publicPath,
                $"[multipart; files={string.Join(',', form.Files.Select(f => $"{f.Name}:{f.FileName}:{f.Length}"))}; fields={string.Join(',', form.Keys)}]", model);
        }
        catch { }

        using var backendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = BackendTimeoutPolicy.Resolve(_gatewaySettings.BackendTimeoutSeconds, [preset]);
        if (timeout > 0) backendCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        try
        {
            using var decision = await RouteDecisionResolver.ResolveAsync(_routingEngine, _queue, routeRequest, cancellationToken);
            var server = decision.Server;
            var wasQueued = decision.Queued;
            double? queueWaitMs = decision.Queued ? decision.QueueWaitMs : null;
            if (_serverManager.GetProvider(server.Id) is not AudioCppProvider provider)
                throw new InvalidOperationException($"{server.Name} is not an audio.cpp server.");

            using var content = BuildMultipart(form);
            var response = await provider.SendBackendAsync(HttpMethod.Post, backendPath, content, HttpCompletionOption.ResponseHeadersRead, backendCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(backendCts.Token);
                response.Dispose();
                var message = AudioCppProvider.AudioError(errorBody) ?? $"audio.cpp returned {(int)response.StatusCode}.";
                if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, message, (int)response.StatusCode); } catch { } }
                return Error((int)response.StatusCode is >= 400 and < 600 ? (int)response.StatusCode : 502, message);
            }

            if (logId != Guid.Empty)
            {
                try { await _requestLogger.LogCompletionAsync(logId, server, preset, new RouteResponse { TotalLatencyMs = sw.Elapsed.TotalMilliseconds }, 200, "audio.cpp transcription response", false, wasQueued, queueWaitMs); } catch { }
            }
            try { await _usage.RecordAsync(routeRequest.ApiKeyId, preset.Name, preset.Id, 0, 0); } catch { }

            await CopyResponseAsync(response, http.Response, backendCts.Token);
            response.Dispose();
            return Results.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var status = ex switch
            {
                ModelNotFoundException => 404,
                ModelModalityMismatchException => 400,
                ModelUnavailableException => 503,
                TimeoutException or OperationCanceledException => 504,
                HttpRequestException { StatusCode: { } code } when (int)code is >= 400 and < 500 => (int)code,
                _ => 502,
            };
            var message = BackendErrorClassifier.ToClientMessage(ex);
            _logger.LogWarning(ex, "Audio transcription failed for {Model}", model);
            if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, message, status); } catch { } }
            return Error(status, message);
        }
    }

    private static MultipartFormDataContent BuildMultipart(IFormCollection form)
    {
        var content = new MultipartFormDataContent();
        foreach (var (key, values) in form)
        {
            if (string.Equals(key, "model", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in values)
                content.Add(new StringContent(value ?? ""), key);
        }
        content.Add(new StringContent(AudioPresetSettings.ServedModelName), "model");
        foreach (var file in form.Files)
        {
            var stream = file.OpenReadStream();
            var part = new StreamContent(stream);
            if (!string.IsNullOrWhiteSpace(file.ContentType))
                part.Headers.ContentType = MediaTypeHeaderValue.Parse(file.ContentType);
            content.Add(part, file.Name, file.FileName);
        }
        return content;
    }

    private (ModelPreset? Preset, IResult? Error) ResolveAudioPreset(string model)
    {
        var candidates = _presetManager.FindAllByModelName(model);
        if (candidates.Count == 0)
            return (null, Error(404, $"Model '{model}' not found."));
        var allowed = candidates.Where(p => _apiKeyContext.IsModelAllowed(p.Id)).ToList();
        if (allowed.Count == 0)
            return (null, Error(403, $"Model '{model}' is not accessible with this API key."));

        var preset = allowed.FirstOrDefault(p =>
        {
            var owner = _serverManager.GetAllInstances().FirstOrDefault(s => s.Id == p.ServerInstanceId);
            return owner is not null && _engines.ModalityOf(owner.Engine) == EngineModality.Audio;
        });
        if (preset is null)
            return (null, Error(400, $"Model '{model}' is not an audio model."));

        return (preset, null);
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static string SummarizeJson(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                foreach (var key in new[] { "input", "lyrics", "text", "prompt", "audio_base64" })
                {
                    if (root[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 200)
                        root[key] = s[..200] + $"… <{s.Length} chars>";
                }
                if (root["request"] is JsonObject req)
                {
                    foreach (var key in new[] { "audio_base64", "text", "lyrics" })
                        if (req[key] is JsonValue rv && rv.TryGetValue<string>(out var rs) && rs.Length > 200)
                            req[key] = $"<{rs.Length} chars omitted>";
                    if (req["voice_ref"] is JsonObject vr && vr["data"] is JsonValue dv && dv.TryGetValue<string>(out var ds) && ds.Length > 200)
                        vr["data"] = $"<{ds.Length} chars omitted>";
                }
                if (root["requests"] is JsonArray arr)
                    foreach (var item in arr.OfType<JsonObject>())
                        if (item["audio_base64"] is JsonValue av && av.TryGetValue<string>(out var a) && a.Length > 200)
                            item["audio_base64"] = $"<{a.Length} chars omitted>";
                return root.ToJsonString();
            }
        }
        catch { }
        return LargeValueRedactor.Redact(body);
    }

    private static IResult Error(int statusCode, string message) =>
        Results.Json(new { error = new { message, type = statusCode == 404 ? "not_found_error" : "invalid_request_error" } }, statusCode: statusCode);

    private static async Task CopyResponseAsync(HttpResponseMessage response, HttpResponse target, CancellationToken token)
    {
        target.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers)
        {
            if (header.Key.StartsWith("X-AudioCPP-", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                target.Headers[header.Key] = header.Value.ToArray();
            }
        }
        if (response.Content.Headers.ContentType is { } ct)
            target.ContentType = ct.ToString();
        if (response.Content.Headers.ContentLength is { } length)
            target.ContentLength = length;
        target.Headers.CacheControl = "no-cache";

        await using var upstream = await response.Content.ReadAsStreamAsync(token);
        await upstream.CopyToAsync(target.Body, token);
    }
}
